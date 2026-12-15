using System.Runtime.InteropServices;
using System.Windows;

namespace AiKeypad;

internal enum TaskbarCommand { None, Collapse, Restore, ReturnFocus }

// What a click on the taskbar button means, decided in one place. The panel never takes the focus, so Windows reports the click as a
// system command: "minimize" while the panel is shown collapses it (the same as the minus key, position saved first), "restore" while it is
// collapsed brings it back. Every other message (activation, focus, Alt+Tab) is left alone so the target of the keys never changes.
internal static class TaskbarMessages
{
    internal const int WmSysCommand = 0x0112, ScMinimize = 0xF020, ScRestore = 0xF120, WmActivate = 0x0006;
    // An activation this soon after the panel was shown is the shell finishing that show, not a second click.
    internal const long ShowGraceMs = 500;
    // The panel is never in the foreground, so the shell does not send "minimize" for a click on the button of a shown window: it only activates it.
    // That activation counts as a click only when the mouse is on the taskbar (sourceClass) and the panel was not shown a moment ago.
    internal static TaskbarCommand Decide(int message, nint wParam, bool presented, bool minimized, string sourceClass = "", long sinceShownMs = long.MaxValue)
    {
        if (message == WmActivate)
        {
            if ((wParam.ToInt64() & 0xFFFF) == 0 || !presented || !TaskbarSource.IsTaskbar(sourceClass)) return TaskbarCommand.None;
            return sinceShownMs < ShowGraceMs ? TaskbarCommand.ReturnFocus : TaskbarCommand.Collapse;
        }
        if (message != WmSysCommand) return TaskbarCommand.None;
        var command = (int)(wParam.ToInt64() & 0xFFF0);
        if (command == ScMinimize && presented) return TaskbarCommand.Collapse;
        if (command == ScRestore && minimized) return TaskbarCommand.Restore;
        return TaskbarCommand.None;
    }
}

// The thin layer over the system for TaskbarMessages: where the mouse is, and giving the foreground back.
internal static class TaskbarSource
{
    internal static bool IsTaskbar(string className) => className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd";
    // The class of the top-level window under the mouse; empty when it cannot be read.
    internal static string UnderCursor()
    {
        if (!GetCursorPos(out var point)) return "";
        var window = WindowFromPoint(point); if (window == 0) return "";
        var root = GetAncestor(window, 2); if (root == 0) root = window;
        var text = new System.Text.StringBuilder(64);
        return GetClassName(root, text, text.Capacity) > 0 ? text.ToString() : "";
    }
    internal static void ReturnForeground(nint window) { if (window != 0 && IsWindow(window)) _ = SetForegroundWindow(window); }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
}

internal static class TaskbarPolicy
{
    // With the setting on the button stays while the panel is shown; hidden never shows it; minimized always does (it is the way back).
    internal static bool ShowButton(bool setting, bool visible, bool minimized) => minimized || (setting && visible);
}

internal sealed class PanelWindowState(Window window, Func<bool>? taskbarIcon = null)
{
    internal bool Minimized => window.WindowState == WindowState.Minimized;
    internal bool Presented => window.IsVisible && !Minimized;
    internal bool KeepReading => window.IsVisible || Minimized;

    internal void Minimize(Action savePosition)
    {
        if (Minimized) return;
        savePosition();
        window.ShowInTaskbar = true;
        window.WindowState = WindowState.Minimized;
    }

    internal void Restore()
    {
        if (Minimized) window.WindowState = WindowState.Normal;
        SyncTaskbar();
    }

    internal void SyncTaskbar() => window.ShowInTaskbar = TaskbarPolicy.ShowButton(taskbarIcon?.Invoke() ?? false, window.IsVisible, Minimized);

    internal void Toggle(Action show) { if (Presented) window.Hide(); else show(); }
    // A second launch (the desktop icon double-clicked while the program runs) brings back a minimized or hidden panel.
    internal bool Reveal(Action show) { if (Presented) return false; show(); return true; }
}
