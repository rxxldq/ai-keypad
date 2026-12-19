using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using Xunit.Abstractions;

namespace AiKeypad.Tests;

public sealed class StartupCostTests(ITestOutputHelper output)
{
    private sealed class NoRunner : IQuotaRefreshRunner
    {
        public Task<bool> RunAsync(bool manual, CancellationToken cancellationToken) => throw new InvalidOperationException("Read-only fixture");
    }

    [Fact]
    public void RenderQueueMergesEveryRequestOfOneDispatcherTurnIntoOneRender()
    {
        var renders = 0;
        PresentationTests.Sta(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher; var queue = new RenderQueue(dispatcher, () => renders++);
            for (var i = 0; i < 5; i++) queue.Request();
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(1, renders);
            queue.Request(); queue.Request(); dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Assert.Equal(2, renders);
        });
    }

    [Fact]
    public void MeasureReportsStartupPhasesAndProcessCpuAsNumbersOnly()
    {
        using var f = new ServiceFiles(); var missing = f.FilePath("missing"); var metrics = new ReadMetrics();
        var quota = new QuotaService(f.Json("quota.json", new { }), new NoRunner());
        var conversations = new ConversationService([new ClaudeConversationSource(f.Root, missing)]);
        PresentationTests.Sta(() => Measurement.Run(2, new PanelSettings(), metrics, conversations, new(missing, missing, missing, missing, missing, missing), quota));
        using var buffer = new MemoryStream(); Measurement.Write(buffer, metrics);
        using var json = JsonDocument.Parse(buffer.ToArray());
        Assert.Equal(new[] { "sources", "renderCount", "startup", "processCpuMilliseconds" }, json.RootElement.EnumerateObject().Select(p => p.Name));
        var phases = json.RootElement.GetProperty("startup").EnumerateArray().ToArray();
        Assert.Equal(new[] { "name", "milliseconds", "processCpuMilliseconds" }, phases[0].EnumerateObject().Select(p => p.Name));
        var names = phases.Select(p => p.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "start", "theme", "firstRender" }, names.Take(3));
        Assert.True(names.Any(n => n!.StartsWith("first") && n != "firstRender"), string.Join(",", names)); Assert.Equal("end", names[^1]);
        Assert.Equal(phases.Select(p => p.GetProperty("milliseconds").GetDouble()).Order(), phases.Select(p => p.GetProperty("milliseconds").GetDouble()));
        Assert.All(phases, p => Assert.True(p.GetProperty("processCpuMilliseconds").GetDouble() > 0));
        Assert.DoesNotContain(f.Root, Encoding(buffer));
        output.WriteLine(string.Join("; ", phases.Select(p => $"{p.GetProperty("name").GetString()}={p.GetProperty("milliseconds").GetDouble():F0}ms/cpu {p.GetProperty("processCpuMilliseconds").GetDouble():F0}ms")));
    }
    private static string Encoding(MemoryStream buffer) => System.Text.Encoding.UTF8.GetString(buffer.ToArray());

    // A launch used to read the last 2 MiB of every recent transcript again. With checkpoints a launch reads only what was appended.
    [Fact]
    public void RestartReadsOnlyAppendedBytesInsteadOfEveryTranscriptTailAgain()
    {
        using var f = new ServiceFiles(); var rows = new System.Text.StringBuilder(); var now = DateTimeOffset.UtcNow;
        string Stamp() => DateTimeOffset.UtcNow.ToString("O");
        for (var i = 0; i < 24; i++)
        {
            var path = f.FilePath($"rollout-{i}.jsonl");
            using (var writer = new StreamWriter(path))
            {
                writer.WriteLine(JsonSerializer.Serialize(new { type = "session_meta", timestamp = Stamp(), payload = new { cwd = @"C:\Example\P", timestamp = Stamp() } }));
                writer.WriteLine(JsonSerializer.Serialize(new { type = "event_msg", timestamp = Stamp(), payload = new { type = "task_started", turn_id = "t" } }));
                writer.WriteLine(JsonSerializer.Serialize(new { type = "turn_context", timestamp = Stamp(), payload = new { turn_id = "t", model = "gpt-6.1-sol", effort = "high" } }));
                for (var line = 0; line < 1500; line++)
                    writer.WriteLine(JsonSerializer.Serialize(new { type = "response_item", timestamp = Stamp(), payload = new { type = line % 3 == 0 ? "function_call" : "function_call_output", name = "exec_command", call_id = "c" + line, arguments = "{}", output = new string('o', 1200) } }));
            }
            rows.Append($"INSERT INTO threads VALUES('t{i}','','w','C:\\Example\\P','','','exec','{path.Replace("'", "''")}',{now.ToUnixTimeMilliseconds() - i});");
        }
        var db = f.Database("codex.sqlite", "CREATE TABLE threads(id TEXT,title TEXT,name TEXT,cwd TEXT,model TEXT,reasoning_effort TEXT,source TEXT,rollout_path TEXT,recency_at_ms INTEGER); CREATE TABLE thread_spawn_edges(parent_thread_id TEXT,child_thread_id TEXT,status TEXT);" + rows);
        var missing = f.FilePath("missing");
        var paths = new WorkMonitorPaths(db, missing, missing, missing, missing, missing) { TraceCache = f.FilePath("trace.json") };
        var total = Enumerable.Range(0, 24).Sum(i => new FileInfo(f.FilePath($"rollout-{i}.jsonl")).Length);

        using var process = Process.GetCurrentProcess(); var cpu = process.TotalProcessorTime; var watch = Stopwatch.StartNew();
        var first = new WorkMonitorCollector(paths); Assert.Equal(24, first.Read().Tasks.Count); first.Flush();
        var firstMs = watch.Elapsed.TotalMilliseconds; process.Refresh(); var firstCpu = (process.TotalProcessorTime - cpu).TotalMilliseconds;

        cpu = process.TotalProcessorTime; watch.Restart();
        var second = new WorkMonitorCollector(paths); var snapshot = second.Read();
        var secondMs = watch.Elapsed.TotalMilliseconds; process.Refresh(); var secondCpu = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Assert.All(snapshot.Tasks, t => { Assert.Equal("gpt-6.1-sol", t.ModelId); Assert.Equal("high", t.Effort); });
        output.WriteLine($"files=24 bytes={total} first_launch_ms={firstMs:F0} cpu={firstCpu:F0} read={first.TranscriptBytesRead}; restart_ms={secondMs:F0} cpu={secondCpu:F0} read={second.TranscriptBytesRead}");
        Assert.True(first.TranscriptBytesRead > total * .9);
        Assert.True(second.TranscriptBytesRead < total / 100, "restart read " + second.TranscriptBytesRead);
    }
}
