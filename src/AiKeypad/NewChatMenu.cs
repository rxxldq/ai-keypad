using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace AiKeypad;

internal sealed class NewChatMenu
{
    private readonly Button _anchor;
    private readonly Action<TargetApp> _choose;
    private readonly Action _close;
    private readonly IReadOnlyList<AppDefinition> _apps;
    private readonly SoftButton[] _rows;
    private Popup? _popup;
    private MenuInput? _input;
    private int _selected;
    private bool _closed;

    internal Border Content { get; }

    internal NewChatMenu(Button anchor, IReadOnlyList<AppDefinition> apps, Action<TargetApp> choose, Action close)
    {
        _anchor = anchor;
        _apps = apps;
        _choose = choose;
        _close = close;
        _rows = apps.Select((app, index) =>
        {
            var row = SoftUi.Button(app.DisplayName, action: () => Choose(index), height: 34);
            row.CornerRadius = new(7);
            row.ForegroundKey = "Text";
            row.Background = System.Windows.Media.Brushes.Transparent;
            return row;
        }).ToArray();
        Content = new SoftSurface(SoftUi.Stack(_rows), radius: 8, padding: new Thickness(3))
        {
            Width = Math.Max(98, anchor.ActualWidth)
        };
        Content.Resources.MergedDictionaries.Add(Theme.Resources);
        Content.SetResourceReference(Border.BorderBrushProperty, "Line");
        Content.PreviewKeyDown += (_, e) => e.Handled = HandleKey(e.Key);
        Select(0);
    }

    internal void Show()
    {
        if (PresentationSource.FromVisual(_anchor) is null) return;
        _popup = new Popup
        {
            Child = Content, PlacementTarget = _anchor, Placement = PlacementMode.Top,
            AllowsTransparency = true, StaysOpen = true
        };
        var foreground = WindowsForeground.GetForegroundWindow();
        _popup.Closed += (_, _) => { if (!_closed) _close(); };
        _popup.IsOpen = true;
        if (PresentationSource.FromVisual(Content) is HwndSource source)
        {
            NonActivatingWindow.ApplyNoActivateStyle(source.Handle);
            var leftTop = _anchor.PointToScreen(new Point());
            var rightBottom = _anchor.PointToScreen(new Point(_anchor.ActualWidth, _anchor.ActualHeight));
            var trigger = new Rect(leftTop, rightBottom);
            _input = new MenuInput(Content.Dispatcher, foreground, HandleKey, _close, point =>
            {
                var bounds = NonActivatingWindow.Bounds(source.Handle);
                return trigger.Contains(point) || new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height).Contains(point);
            });
            if (!_input.WatchesMouse) _popup.StaysOpen = false;
        }
    }

    internal void Close()
    {
        _closed = true;
        _input?.Dispose();
        _input = null;
        if (_popup is null) return;
        _popup.IsOpen = false;
        _popup.Child = null;
        _popup = null;
    }

    internal bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.Up: Select((_selected + _rows.Length - 1) % _rows.Length); return true;
            case Key.Down: Select((_selected + 1) % _rows.Length); return true;
            case Key.Enter: Choose(_selected); return true;
            case Key.Escape: _close(); return true;
            default: return false;
        }
    }

    private void Select(int index)
    {
        _rows[_selected].Background = System.Windows.Media.Brushes.Transparent;
        _selected = index;
        _rows[_selected].SetResourceReference(Control.BackgroundProperty, "Selection");
    }

    private void Choose(int index)
    {
        if (!_closed) _choose(_apps[index].Id);
    }

    // The popup leaves keyboard focus in the current app. Handle only the four unmodified
    // menu keys while it is open, and observe outside clicks without consuming them.
    private sealed class MenuInput : IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly nint _foreground;
        private readonly Func<Key, bool> _key;
        private readonly Action _close;
        private readonly Func<Point, bool> _inside;
        private readonly Hook _keyboardCallback, _mouseCallback;
        private readonly HashSet<Key> _pressed = [];
        private nint _keyboard, _mouse;
        private bool _disposed;

        internal MenuInput(Dispatcher dispatcher, nint foreground, Func<Key, bool> key, Action close, Func<Point, bool> inside)
        {
            _dispatcher = dispatcher;
            _foreground = foreground;
            _key = key;
            _close = close;
            _inside = inside;
            _keyboardCallback = Keyboard;
            _mouseCallback = Mouse;
            var module = GetModuleHandle(null);
            _keyboard = SetWindowsHookEx(13, _keyboardCallback, module, 0);
            _mouse = SetWindowsHookEx(14, _mouseCallback, module, 0);
        }

        internal bool WatchesMouse => _mouse != 0;

        private nint Keyboard(int code, nint message, nint data)
        {
            if (!_disposed && code >= 0 && WindowsForeground.GetForegroundWindow() == _foreground &&
                (Marshal.ReadInt32(data, 8) & 0x10) == 0) // Ignore injected input.
            {
                var key = Marshal.ReadInt32(data) switch
                {
                    0x26 => Key.Up, 0x28 => Key.Down, 0x0D => Key.Enter, 0x1B => Key.Escape, _ => Key.None
                };
                if (key != Key.None && message == 0x0100 && (_pressed.Contains(key) || !WindowsInput.AnyModifierHeld()))
                {
                    _pressed.Add(key);
                    return 1;
                }
                if (key != Key.None && message == 0x0101 && _pressed.Remove(key))
                {
                    if (!WindowsInput.AnyModifierHeld())
                        Queue(() => { if (WindowsForeground.GetForegroundWindow() == _foreground) _key(key); });
                    return 1;
                }
            }
            return CallNextHookEx(0, code, message, data);
        }

        private nint Mouse(int code, nint message, nint data)
        {
            if (!_disposed && code >= 0 && message.ToInt64() is 0x0201 or 0x0204 or 0x0207 or 0x020B)
            {
                var point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
                if (!_inside(point)) Queue(_close);
            }
            return CallNextHookEx(0, code, message, data);
        }

        private void Queue(Action action) =>
            _ = _dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (!_disposed) action(); });

        public void Dispose()
        {
            _disposed = true;
            if (_keyboard != 0) { _ = UnhookWindowsHookEx(_keyboard); _keyboard = 0; }
            if (_mouse != 0) { _ = UnhookWindowsHookEx(_mouse); _mouse = 0; }
        }

        private delegate nint Hook(int code, nint message, nint data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SetWindowsHookEx(int id, Hook callback, nint module, uint thread);
        [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    }
}
