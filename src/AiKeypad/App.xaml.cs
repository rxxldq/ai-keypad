using System.Text;
using System.Windows;

namespace AiKeypad;

public partial class App : Application
{
    private SingleInstance? _instance;
    private MicroTrayIcon? _tray;
    private MainWindow? _panel;
    private bool _exiting;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // An unexpected exception on the UI thread shows a short status and the program carries on.
        DispatcherUnhandledException += (_, args) => args.Handled = Safe.Unhandled(args.Exception, text => _panel?.SetStatus(text));
        Safe.Fire(() => StartAsync(e), _ => { if (_panel is null) Shutdown(1); });
    }
    private async Task StartAsync(StartupEventArgs e)
    {
        var startup = StartupOptions.Parse(e.Args);
        if (startup.Probe)
        {
            await ProbeAsync();
            return;
        }
        try
        {
            _instance = new SingleInstance(startup: startup.Startup);
            if (!_instance.IsFirst) { Shutdown(); return; }
            _panel = new MainWindow();
            MainWindow = _panel;
            _panel.Closed += (_, _) => ExitPanel();
            _panel.ExitRequested = ExitPanel;
            _tray = new MicroTrayIcon(_panel, ExitPanel);
            _panel.ShowMenu = _tray.ShowAtCursor;
            _instance.Listen(
                () => { if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(() => { _panel?.RevealPanel(); _panel?.ShowLauncher(); }); },
                // Launched again by the login entry while already running: the full-screen state and the setting decide.
                CreateStartupListener(new DesktopStartupEnvironment(),
                    async () => _panel is null || Dispatcher.HasShutdownStarted ? null : await Dispatcher.InvokeAsync(() => _panel?.Settings),
                    () => Dispatcher.InvokeAsync(() => _panel?.ShowLauncher()).Task,
                    () => Dispatcher.InvokeAsync(() => _panel?.RestoreMinimizedPanel()).Task));
            _panel.InitializePanel();
            Safe.Fire(() => ClaudeStatuslineSettings.Default.CleanupAfterStartupAsync());
            if (startup.ShowPanel) _panel.ShowPanel();
            // First run: the tutorial opens once, without taking the focus, and the launcher waits for the next start.
            if (GuideFlow.ShowAtStartup(_panel.Settings)) _panel.ShowGuide(automatic: true);
            else if (await new StartupCoordinator(new DesktopStartupEnvironment()).ShouldShowLauncherAsync(startup, _panel.Settings)) _panel.ShowLauncher();
        }
        catch (Exception e1) when (e1 is System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException)
        {
            Shutdown(1);
        }
    }
    internal static Action CreateStartupListener(IStartupEnvironment environment,
        Func<Task<PanelSettings?>> readSettings, Func<Task> showLauncher, Func<Task>? restoreMinimized = null) => () => Safe.Fire(async () =>
    {
        if (restoreMinimized is not null) await restoreMinimized();
        if (await readSettings() is { } settings &&
            await new StartupCoordinator(environment).ShouldShowLauncherAsync(new(Probe: false, Startup: true, Background: false), settings))
            await showLauncher();
    });

    private void ExitPanel()
    {
        if (_exiting) return;
        _exiting = true;
        Shutdown();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _panel?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
    internal static string AppendProbeCounts(StringBuilder output, IReadOnlyList<ButtonInfo> buttons) =>
        output.AppendLine($"buttons={buttons.Count} enabled={buttons.Count(button => button.Enabled)} " +
            $"offscreen={buttons.Count(button => button.Offscreen)}").ToString();

    private async Task ProbeAsync()
    {
        var code = 0;
        try
        {
            await Task.Delay(3000);
            var text = await Task.Run(() =>
            {
                var foreground = new WindowsForeground();
                var target = foreground.Read();
                var builder = new StringBuilder($"目标：{target.App}{Environment.NewLine}");
                if (!target.IsValid) return builder.AppendLine("当前前台不是受支持的目标").ToString();
                var buttons = new WindowsButtons().Query(target.Handle);
                if (foreground.Read() != target) return "目标已改变，请重新诊断";
                return AppendProbeCounts(builder, buttons);
            }).WaitAsync(TimeSpan.FromSeconds(3));
            Directory.CreateDirectory(AppPaths.Root);
            await File.WriteAllTextAsync(Path.Combine(AppPaths.Root, "probe.txt"), text, new UTF8Encoding(false));
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException or System.Windows.Automation.ElementNotAvailableException or InvalidOperationException)
        { code = 1; }
        Shutdown(code);
    }
}
