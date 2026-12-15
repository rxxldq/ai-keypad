using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AiKeypad;

public sealed record StartupOptions(bool Probe, bool Startup, bool Background)
{
    public bool ShowPanel => !Probe && (Startup || !Background);
    public static StartupOptions Parse(IEnumerable<string> arguments)
    {
        var args = arguments.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(args.Contains("--probe"), args.Contains("--startup"), args.Contains("--background"));
    }
    public static string RunCommand(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || executable.IndexOfAny(['"', '\r', '\n']) >= 0) throw new ArgumentException("程序路径不合格", nameof(executable));
        return '"' + executable + "\" --startup";
    }
}
public interface IStartupEnvironment
{
    bool ExplorerReady { get; }
    bool ForegroundIsFullscreen { get; }
}
public sealed class DesktopStartupEnvironment : IStartupEnvironment
{
    public bool ExplorerReady
    {
        get
        {
            var ready = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
                using (process) { try { ready |= process.MainWindowHandle != 0; } catch (InvalidOperationException) { } }
            return ready || GetShellWindow() != 0;
        }
    }
    public bool ForegroundIsFullscreen
    {
        get
        {
            var window = WindowsForeground.GetForegroundWindow();
            if (window == 0 || window == GetShellWindow() || window == GetDesktopWindow() || !GetWindowRect(window, out var rect)) return false;
            var screen = System.Windows.Forms.Screen.FromHandle(window).Bounds;
            return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
}
public sealed class StartupCoordinator(IStartupEnvironment environment, TimeSpan? timeout = null, TimeSpan? pollInterval = null)
{
    private int _asked;
    // Returns a request for the future UI. No window is constructed or activated.
    public Task<bool> ShouldShowLauncherAsync(StartupOptions options, PanelSettings settings, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (options.Probe || !options.Startup || !settings.AskOnStartup || Interlocked.Exchange(ref _asked, 1) != 0) return false;
        var watch = Stopwatch.StartNew(); var limit = timeout ?? TimeSpan.FromSeconds(20);
        while (!environment.ExplorerReady)
        {
            if (watch.Elapsed >= limit) return false;
            await Task.Delay(pollInterval ?? TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }
        return !environment.ForegroundIsFullscreen;
    }, cancellationToken);
}
