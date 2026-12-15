using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiKeypad;

internal readonly record struct PixelRect(int Left, int Top, int Width, int Height)
{
    public long Right => (long)Left + Width;
    public long Bottom => (long)Top + Height;
    internal bool IsIconic => Left == -32000 && Top == -32000;
    public bool Contains(PixelRect rect) => rect.Width > 0 && rect.Height > 0 &&
        rect.Left >= Left && rect.Top >= Top && rect.Right <= Right && rect.Bottom <= Bottom;
}
internal sealed record MonitorArea(PixelRect Work, double Scale, bool Primary);

internal static class PositionStore
{
    public const int PanelWidth = 340, PanelHeight = 200;
    // The least of the panel's corner that must stay inside the screen to be grabbed, in pixels.
    private const int GrabWidth = 40, GrabHeight = 24;
    private sealed record SavedPosition(int X, int Y);
    internal static PixelRect Restore(int? x, int? y, IReadOnlyList<MonitorArea> monitors)
    {
        if (monitors.Count == 0) return new(20, 20, PanelWidth, PanelHeight);
        // The saved corner is the user's anchor: it stays as it is whenever it is on a screen. A panel that does not fit from there is only
        // drawn inside the screen (PanelAnchor.Resolve), which never changes the anchor. Only a corner too close to the right or lower edge
        // to be grabbed is pulled in, and a corner on no screen goes to the default place.
        if (x.HasValue && y.HasValue)
            foreach (var monitor in monitors)
            {
                var work = monitor.Work;
                if (x.Value < work.Left || x.Value >= work.Right || y.Value < work.Top || y.Value >= work.Bottom) continue;
                return Sized((int)Math.Min(x.Value, work.Right - GrabWidth), (int)Math.Min(y.Value, work.Bottom - GrabHeight), monitor.Scale);
            }
        var primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        var size = Sized(0, 0, primary.Scale);
        var margin = (int)Math.Round(16 * primary.Scale);
        return size with {
            Left = (int)Math.Max(primary.Work.Left, primary.Work.Right - size.Width - margin),
            Top = (int)Math.Max(primary.Work.Top, primary.Work.Bottom - size.Height - margin)
        };
    }
    private static PixelRect Sized(int x, int y, double scale) =>
        new(x, y, (int)Math.Round(PanelWidth * scale), (int)Math.Round(PanelHeight * scale));
    public static PixelRect Load()
    {
        SavedPosition? saved = null;
        try { saved = JsonSerializer.Deserialize<SavedPosition>(File.ReadAllText(Path.Combine(AppPaths.Root, "position.json"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return Restore(saved?.X, saved?.Y, Monitors());
    }
    public static bool Save(PixelRect bounds, PixelRect previous, string? path = null)
    {
        // Windows can report this iconic rectangle while the window is minimizing.
        if (bounds.IsIconic) return true;
        if (bounds.Left == previous.Left && bounds.Top == previous.Top) return true;
        path ??= Path.Combine(AppPaths.Root, "position.json");
        try
        {
            var original = LocalJsonFile.Read(path);
            var doc = original is null ? new JsonObject() : LocalJsonFile.Parse(original) as JsonObject ?? throw new JsonException();
            if (original is null || bounds.Left != previous.Left) doc["X"] = bounds.Left;
            if (original is null || bounds.Top != previous.Top) doc["Y"] = bounds.Top;
            LocalJsonFile.Write(path, original, doc);
            return true;
        }
        catch (Exception e) when (LocalJsonFile.Failure(e)) { return false; }
    }
    public static IReadOnlyList<MonitorArea> Monitors()
    {
        var monitors = new List<MonitorArea>();
        MonitorEnum callback = (nint monitor, nint dc, ref NativeRect bounds, nint data) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return true;
            var scale = GetDpiForMonitor(monitor, 0, out var x, out _) == 0 ? x / 96d : 1;
            monitors.Add(new(new(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top), scale, (info.Flags & 1) != 0));
            return true;
        };
        _ = EnumDisplayMonitors(0, 0, callback, 0);
        return monitors;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo
    { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    private delegate bool MonitorEnum(nint monitor, nint dc, ref NativeRect rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnum callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
}
