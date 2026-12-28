using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace AiKeypad;

internal static class Measurement
{
    internal static bool TryRun(string[] args)
    {
        if (!args.Any(a => a.Equals("--measure", StringComparison.OrdinalIgnoreCase))) return false;
        if (args.Length != 3 || !args[0].Equals("--measure", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(args[1], out var seconds) || seconds is < 1 or > 4_294_966 || string.IsNullOrWhiteSpace(args[2]))
        { Environment.ExitCode = 2; return true; }
        try
        {
            using var output = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var metrics = new ReadMetrics();
            foreach (var source in new[] { "conversation.Claude", "conversation.Codex", "conversation.Nimbalyst",
                "project.Claude", "project.Codex", "project.Nimbalyst", "quota.snapshot", "work.Claude", "work.Codex", "work.Nimbalyst", "work.路由" })
                metrics.Register(source);
            var settings = SettingsStore.Default.Load();
            Run(seconds, settings, metrics, ConversationService.CreateDefault(), WorkMonitorPaths.ForRouting(settings.RoutingLogPath),
                QuotaService.CreateDefault(settings, allowRefresh: false));
            Write(output, metrics);
            Environment.ExitCode = 0;
        }
        catch (Exception) { Environment.ExitCode = 1; }
        return true;
    }

    internal static void Run(int seconds, PanelSettings settings, ReadMetrics metrics, ConversationService conversations,
        WorkMonitorPaths paths, QuotaService quota)
    {
        metrics.Mark("start");
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var completion = dispatcher.InvokeAsync(async () =>
        {
            // Use the normal panel presentation and service intervals, with no native window/tray or target actions.
            var view = new PanelView { Metrics = metrics, DivisionEnabled = settings.Division };
            view.State.Collapsed = settings.ConversationsCollapsed;
            Theme.Apply(settings.Theme); metrics.Mark("theme");
            var shell = new SoftSurface(view, "Shell", 32, new Thickness(11)) { Width = PanelView.ShellWidth };
            shell.Resources.MergedDictionaries.Add(Theme.Resources);
            void Render()
            {
                view.Render();
                shell.Measure(new Size(PanelView.ShellWidth, double.PositiveInfinity));
                shell.Arrange(new Rect(0, 0, PanelView.ShellWidth, shell.DesiredSize.Height));
            }
            var renders = new RenderQueue(dispatcher, Render);
            await using var conversationLifetime = conversations;
            conversations.Metrics = metrics;
            await using var work = new SharedWork(new(paths, metrics: metrics, progressOnly: !settings.Division));
            quota.Metrics = metrics;
            conversations.Changed += snapshot => _ = dispatcher.BeginInvoke(() =>
            {
                view.Conversations = snapshot.Visible;
                view.Recent = snapshot.Recent;
                metrics.MarkOnce("firstConversations"); renders.Request();
            });
            work.Changed += () => _ = dispatcher.BeginInvoke(() => { view.Groups = work.Groups; metrics.MarkOnce("firstWork"); renders.Request(); });
            quota.Changed += snapshot => _ = dispatcher.BeginInvoke(() => { view.Quotas = snapshot; metrics.MarkOnce("firstQuota"); renders.Request(); });
            Render(); metrics.Mark("firstRender");
            _ = Task.Run(async () =>
            {
                var watch = Stopwatch.StartNew();
                foreach (var mark in new[] { 1, 5, 20, 60 })
                {
                    if (mark >= seconds) break;
                    var wait = TimeSpan.FromSeconds(mark) - watch.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);
                    metrics.Mark("cpu" + mark + "s");
                }
            });
            conversations.SetPresentation(true, true);
            work.SetPanel(true);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    await quota.ReadAsync(lifetime.Token);
                    await Task.Delay(TimeSpan.FromMinutes(10), lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }).Task.Unwrap();
        _ = completion.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        completion.GetAwaiter().GetResult();
        metrics.Mark("end");
    }

    internal static void Write(Stream output, ReadMetrics metrics)
    {
        var options = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var phases = metrics.Phases();
        // Counters only: phase names and numbers, never a title, a path or a line of a transcript.
        if (phases.Length == 0) JsonSerializer.Serialize(output, new { sources = metrics.Snapshot(), renderCount = metrics.Renders }, options);
        else JsonSerializer.Serialize(output, new { sources = metrics.Snapshot(), renderCount = metrics.Renders, startup = phases, processCpuMilliseconds = ReadMetrics.ProcessCpu() }, options);
    }
}
