using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Threading;

namespace AiKeypad;

// Retains the original WindowsProcessImage approach: limited query rights, full image path.
internal static class WindowsProcessImage
{
    internal static bool TryGetPath(uint processId, out string path)
    {
        path = "";
        var process = OpenProcess(0x1000, false, processId);
        if (process == 0) return false;
        try
        {
            var buffer = new StringBuilder(32768);
            var length = buffer.Capacity;
            if (!QueryFullProcessImageName(process, 0, buffer, ref length)) return false;
            path = buffer.ToString();
            return true;
        }
        finally { _ = CloseHandle(process); }
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(nint process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}

internal sealed class WindowsForeground(Func<string?, TargetApp>? identify = null) : IForeground
{
    public Target Read()
    {
        var window = GetForegroundWindow();
        _ = GetWindowThreadProcessId(window, out var id);
        var path = WindowsProcessImage.TryGetPath(id, out var image) ? image : null;
        var app = identify is null ? TargetIdentity.FromPath(path) : identify(path);
        return new Target(window, app) { ImagePath = path };
    }
    internal static bool IsOwnWindow(nint window) =>
        window != 0 && GetWindowThreadProcessId(window, out var id) != 0 && id == Environment.ProcessId;

    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}

internal sealed class TargetTracker : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly IForeground _foreground;
    private readonly WinEventDelegate _callback;
    private nint _hook;
    private bool _disposed;
    public Target Current { get; private set; }
    public event Action<Target>? Changed;
    public TargetTracker(Dispatcher dispatcher, IForeground foreground)
    {
        _dispatcher = dispatcher;
        _foreground = foreground;
        _callback = OnForeground;
        _hook = SetWinEventHook(3, 3, 0, _callback, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND, OUTOFCONTEXT
        if (_hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        Refresh();
    }
    private void OnForeground(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (!_disposed && !_dispatcher.HasShutdownStarted) _ = _dispatcher.BeginInvoke(Refresh);
    }
    private void Refresh()
    {
        if (_disposed) return;
        var next = _foreground.Read();
        _ = WindowsForeground.GetWindowThreadProcessId(next.Handle, out var id);
        Current = RetainForPanel(Current, next, id == Environment.ProcessId, IsTaskbar(next.Handle));
        Changed?.Invoke(Current);
    }
    internal static Target RetainForPanel(Target current, Target next, bool panelProcess, bool taskbar = false) =>
        panelProcess || taskbar || next.Handle == 0 ? current : next;

    private static bool IsTaskbar(nint window)
    {
        var name = new StringBuilder(32);
        return GetClassName(window, name, name.Capacity) != 0 && name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }
    public void Dispose()
    {
        _disposed = true;
        if (_hook != 0) { _ = UnhookWinEvent(_hook); _hook = 0; }
        GC.KeepAlive(_callback);
    }
    private delegate void WinEventDelegate(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventDelegate callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int capacity);
}

internal sealed class WindowsInput : IInput
{
    public bool ModifiersHeld() => AnyModifierHeld();
    internal static bool AnyModifierHeld() => new[] { 0x11, 0x12, 0x10, 0x5B, 0x5C, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 }
        .Any(key => (GetAsyncKeyState(key) & 0x8000) != 0);
    public bool Send(ushort key, bool up)
    {
        var packet = new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Key = key, Flags = up ? 2u : 0 } } };
        return SendInput(1, [packet], Marshal.SizeOf<Input>()) == 1;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    { public ushort Key, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    { public int X, Y; public uint Data, Flags, Time; public nuint Extra; }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}

internal sealed class WindowsDocuments : IWindowDocuments
{
    // Worker thread only. The Document elements of the app window carry "<conversation title> - <app>" as their name.
    public IReadOnlyList<string> DocumentNames(nint window)
    {
        var root = AutomationElement.FromHandle(window);
        var request = new CacheRequest { TreeScope = TreeScope.Element };
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        using (request.Activate())
        {
            var elements = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            var names = new List<string>(elements.Count);
            foreach (AutomationElement element in elements)
                if (!element.Cached.IsOffscreen) names.Add(element.Cached.Name ?? "");
            return names;
        }
    }
}

internal sealed class WindowsButtons : IButtons
{
    // Used only on ActionRunner's worker; the UI dispatcher never enters UIA.
    public IReadOnlyList<ButtonInfo> Query(nint window)
    {
        var root = AutomationElement.FromHandle(window);
        var request = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full };
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        using (request.Activate())
        {
            var elements = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            var buttons = new List<ButtonInfo>(elements.Count);
            foreach (AutomationElement element in elements)
            {
                var cached = element.Cached;
                buttons.Add(new ButtonInfo(cached.Name, cached.IsEnabled, cached.IsOffscreen,
                    static () => throw new InvalidOperationException("必须经调用门执行"), element));
            }
            return buttons;
        }
    }
    public Action? PrepareInvoke(ButtonInfo button)
    {
        if (button.Native is not AutomationElement element) return null;
        var current = element.Current;
        if (!current.IsEnabled || current.IsOffscreen || !string.Equals(current.Name, button.Name, StringComparison.Ordinal) ||
            !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return null;
        // Acquisition can block. ActionRunner applies the shared final check and atomic gate
        // after all native preparation, immediately before executing this delegate.
        return () => ((InvokePattern)pattern).Invoke();
    }
}
