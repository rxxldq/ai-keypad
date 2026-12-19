using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace AiKeypad.Tests;

// Fix 13: a failing background action shows a status and never ends the program.
[Collection("Presentation")]
public sealed class Fix3SafetyTests
{
    private sealed class Capture : TraceListener
    {
        public readonly List<string> Lines = [];
        public override void Write(string? message) => Lines.Add(message ?? "");
        public override void WriteLine(string? message) => Lines.Add(message ?? "");
    }
    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "build.ps1"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "src", "AiKeypad");
    }

    [Fact]
    public async Task AFailingActionOnlyShowsAStatusAndLogsTheExceptionTypeNotItsText()
    {
        var capture = new Capture(); Trace.Listeners.Add(capture);
        try
        {
            var status = new List<string>();
            await Safe.Observe(async () => { await Task.Yield(); throw new IOException(@"C:\Example\私人\秘密标题.md"); }, status.Add);
            Assert.Equal([Safe.Failed], status);
            Assert.Contains(capture.Lines, l => l.Contains("IOException"));
            Assert.DoesNotContain(capture.Lines, l => l.Contains("秘密标题") || l.Contains(@"C:\Example\私人"));
            await Safe.Observe(() => throw new OperationCanceledException(), status.Add);   // cancellation is not a failure
            Assert.Single(status);
        }
        finally { Trace.Listeners.Remove(capture); }
    }

    [Fact]
    public void UnhandledDispatcherExceptionIsHandledWithTypeOnly()
    {
        var capture = new Capture(); Trace.Listeners.Add(capture);
        try
        {
            var shown = new List<string>();
            Assert.True(Safe.Unhandled(new InvalidOperationException("标题-PRIVATE"), shown.Add));
            Assert.Equal([Safe.Failed], shown);
            Assert.Contains(capture.Lines, l => l.Contains("InvalidOperationException"));
            Assert.DoesNotContain(capture.Lines, l => l.Contains("PRIVATE"));
        }
        finally { Trace.Listeners.Remove(capture); }
    }

    [Fact]
    public void ARecordedChoiceThatCannotBeWrittenIsReportedNotThrown()
    {
        using var f = new ServiceFiles();
        var path = f.FilePath("projects.json"); File.WriteAllText(path, "{ not json");
        var store = new ProjectsStore(path);
        var project = new ProjectEntry(TargetApp.Claude, "p", "项目", [], null, DateTimeOffset.Now, true);
        Assert.False(store.TryRecordChoice("打开项目", project));
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(f.FilePath("other.json"), "[]");
        Assert.False(new ProjectsStore(path).TryRecordChoice("打开项目", project));       // locked by another handle
    }

    [Fact]
    public void NoAsyncVoidHandlerOrAsyncLambdaOutsideTheSafeWrapperExists()
    {
        var pattern = new Regex(@"\basync\s+void\b|(?:\+?=)\s*async\b", RegexOptions.CultureInvariant);
        var offenders = Directory.EnumerateFiles(SourceRoot(), "*.cs").Concat(Directory.EnumerateFiles(SourceRoot(), "*.xaml.cs"))
            .Distinct().SelectMany(file => File.ReadLines(file).Select((line, i) => (file, i, line)).Where(x => pattern.IsMatch(x.line)))
            .Select(x => Path.GetFileName(x.file) + ":" + (x.i + 1)).ToArray();
        Assert.True(offenders.Length == 0, "route these through Safe.Fire: " + string.Join(", ", offenders));
    }
}

// Fix 15 + 16: the program's exit and its second launch.
public sealed class Fix3LifecycleTests
{
    private static ProcessStartInfo Sleeper()
    {
        var start = new ProcessStartInfo("ping.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-n", "40", "127.0.0.1" }) start.ArgumentList.Add(a);
        return start;
    }
    private static bool Alive(int id) { try { using var p = Process.GetProcessById(id); return !p.HasExited; } catch (ArgumentException) { return false; } }

    [Fact]
    public async Task ExitCancelsTheQuotaChildBeforeTheOtherServicesAreClosed()
    {
        var runner = new NodeQuotaRefreshRunner(_ => Sleeper());
        var service = new QuotaRefreshService(new QuotaService(Path.Combine(Path.GetTempPath(), "missing-quota.json"), runner));
        _ = service.StartAsync();
        for (var i = 0; i < 300 && runner.LastProcessId == 0; i++) await Task.Delay(10);
        var child = runner.LastProcessId; Assert.NotEqual(0, child); Assert.True(Alive(child));
        var aliveWhenOthersStart = true; var watch = Stopwatch.StartNew();
        AppShutdown.Run(service, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), async () => { aliveWhenOthersStart = Alive(child); await Task.Delay(50); });
        Assert.False(aliveWhenOthersStart); Assert.False(Alive(child)); Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task ShutdownCancelsAndWaitsForTheManualQuotaRefresh()
    {
        using var f = new ServiceFiles();
        var runner = new CancellationAwareRefresh();
        var service = new QuotaRefreshService(new QuotaService(f.FilePath("quota.json"), runner));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var refresh = service.RefreshNowAsync();
        await runner.Started.Task.WaitAsync(timeout.Token);
        var closing = service.DisposeAsync().AsTask();
        try
        {
            await runner.Cancelled.Task.WaitAsync(timeout.Token);
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            runner.Release.TrySetResult();
            await refresh;
        }
        await closing.WaitAsync(timeout.Token);
    }

    private sealed class CancellationAwareRefresh : IQuotaRefreshRunner
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> RunAsync(bool manual, CancellationToken token)
        {
            using var registration = token.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            await Cancelled.Task;
            await Release.Task;
            return false;
        }
    }

    [Fact]
    public void ExitDoesNotWaitLongerThanItsLimitsForStuckServices()
    {
        var service = new QuotaRefreshService(new QuotaService(Path.Combine(Path.GetTempPath(), "missing-quota.json"), new NodeQuotaRefreshRunner(_ => Sleeper())));
        var watch = Stopwatch.StartNew();
        AppShutdown.Run(service, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300), () => Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SecondLaunchAtLoginIsReportedAsStartupAndOrdinaryLaunchAsShow()
    {
        var scope = Guid.NewGuid().ToString("N");
        using var first = new SingleInstance(scope); Assert.True(first.IsFirst);
        var shows = 0; var startups = 0;
        first.Listen(() => Interlocked.Increment(ref shows), () => Interlocked.Increment(ref startups));
        using (var second = new SingleInstance(scope, startup: true)) Assert.False(second.IsFirst);
        for (var i = 0; i < 200 && startups == 0; i++) await Task.Delay(10);
        Assert.Equal(1, startups); Assert.Equal(0, shows);
        using (var third = new SingleInstance(scope)) Assert.False(third.IsFirst);
        for (var i = 0; i < 200 && shows == 0; i++) await Task.Delay(10);
        Assert.Equal(1, shows); Assert.Equal(1, startups);
    }

    private sealed class Env(bool fullscreen) : IStartupEnvironment { public bool ExplorerReady => true; public bool ForegroundIsFullscreen => fullscreen; }
    [Fact]
    public void LoginEventListenerPromptsAnInstanceThatWasStartedManually()
    {
        var scope = Guid.NewGuid().ToString("N");
        using var first = new SingleInstance(scope);
        using var shown = new ManualResetEventSlim();
        using var checkedSettings = new ManualResetEventSlim();
        var listener = App.CreateStartupListener(new Env(false),
            () => { checkedSettings.Set(); return Task.FromResult<PanelSettings?>(new(AskOnStartup: true)); },
            () => { shown.Set(); return Task.CompletedTask; });
        first.Listen(() => { }, listener);
        using var second = new SingleInstance(scope, startup: true);
        Assert.False(second.IsFirst);
        Assert.True(checkedSettings.Wait(TimeSpan.FromSeconds(3)));
        Assert.True(shown.Wait(TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(true, false, false)] [InlineData(false, false, false)] [InlineData(false, true, true)]
    public async Task StartupNotificationIsJudgedByFullscreenAndTheAskSetting(bool fullscreen, bool ask, bool expected)
    {
        var settings = new PanelSettings(AskOnStartup: ask);
        Assert.Equal(expected, await new StartupCoordinator(new Env(fullscreen)).ShouldShowLauncherAsync(StartupOptions.Parse(["--startup"]), settings));
    }
}
