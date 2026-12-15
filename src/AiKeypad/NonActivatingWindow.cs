using System.Runtime.InteropServices;

namespace AiKeypad;

// Adapted from Codex Micro Monitor: no activation on show or mouse activation.
internal static class NonActivatingWindow
{
    internal const int WmMouseActivate = 0x0021;
    internal const int MaNoActivate = 3;
    private const int GwlExStyle = -20;
    private const long WsExNoActivate = 0x08000000L;
    public static bool TryHandleMessage(int message, ref bool handled, out nint result)
    {
        result = 0;
        if (message != WmMouseActivate) return false;
        handled = true;
        result = MaNoActivate;
        return true;
    }
    public static void ApplyNoActivateStyle(nint window)
    {
        var style = GetWindowLongPtr(window, GwlExStyle);
        _ = SetWindowLongPtr(window, GwlExStyle, (nint)(style.ToInt64() | WsExNoActivate));
    }
    public static void ShowWithoutActivation(nint window) =>
        _ = SetWindowPos(window, new nint(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
    public static void Move(nint window, PixelRect rect) =>
        _ = SetWindowPos(window, new nint(-1), rect.Left, rect.Top, rect.Width, rect.Height, 0x0010);
    public static void Round(nint window)
    {
        if (!GetWindowRect(window, out var rect)) return;
        var radius = (int)Math.Round(16 * GetDpiForWindow(window) / 96d);
        var region = CreateRoundRectRgn(0, 0, rect.Right - rect.Left + 1, rect.Bottom - rect.Top + 1, radius, radius);
        if (region != 0 && SetWindowRgn(window, region, true) == 0) _ = DeleteObject(region);
    }
    public static PixelRect Bounds(nint window)
    {
        _ = GetWindowRect(window, out var rect);
        return new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }
    public static void Drag(nint window)
    {
        _ = ReleaseCapture();
        _ = SendMessage(window, 0x00A1, 2, 0); // WM_NCLBUTTONDOWN, HTCAPTION
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
}
