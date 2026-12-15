namespace AiKeypad;

internal static class Program
{
    [STAThread]
    public static void Main()
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (args.FirstOrDefault() == ClaudeStatusline.Argument)
        {
            Environment.ExitCode = ClaudeStatusline.Run(args);
            return;
        }
        if (Measurement.TryRun(args) || WorkMonitorDump.TryRun(args)) return;
        // Before WPF constructs its dispatcher/helper windows; also sets native tray DPI mode.
        _ = System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
        AppIdentity.ApplyToProcess();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
