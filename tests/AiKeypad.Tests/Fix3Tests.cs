using System.IO;
using System.Text.Json;
using System.Windows;

namespace AiKeypad.Tests;

// Real-machine findings after the second UI round: plan carry-over, 1-based plan numbers, background agent
// notifications, facts at the head of a long rollout, window titles.
public sealed class Fix3Tests
{
    private static string Json(object value) => JsonSerializer.Serialize(value);
    private static string At(int seconds) => DateTimeOffset.UtcNow.AddSeconds(seconds).ToString("O");
    private static object User(string uuid, string text, int seconds) => new { type = "user", uuid, timestamp = At(seconds), cwd = @"C:\Example\Projects\Fix3", message = new { role = "user", content = text } };
    private static object Plan(string id, int seconds, object input) =>
        new { type = "assistant", uuid = "a" + id, timestamp = At(seconds), cwd = @"C:\Example\Projects\Fix3", message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id, name = "mcp__ccd_turn__update_plan", input } } } };
    private static string Lines(ServiceFiles f, string name, params object[] records) { var path = f.FilePath(name); File.WriteAllLines(path, records.Select(Json)); return path; }
    private static object[] Items(params string[] statuses) => statuses.Select((s, i) => (object)new { content = "步骤" + (i + 1), status = s }).ToArray();
    private static string[] Statuses(WorkMonitorTrace trace) => trace.Plan.Select(p => p.Status).ToArray();

    // ---- 1. the plan outlives "继续" ----
    [Fact]
    public void AContinueMessageKeepsThePlanModelAndDirectoryAndOnlyNewItemsOrAFinishedPlanEndIt()
    {
        using var f = new ServiceFiles();
        var path = Lines(f, "continue.jsonl", User("t1", "做大改造", -60), Plan("p1", -50, new { items = Items("in_progress", "pending", "pending") }), User("t2", "继续", -30), Plan("p2", -20, new { advance = true }));
        var trace = WorkMonitorParsing.Claude(path, includeDispatches: false);
        Assert.Equal(new[] { "completed", "in_progress", "pending" }, Statuses(trace));
        Assert.Equal("t2", trace.Turn); Assert.Equal("claude-opus-5-5", trace.Model); Assert.Equal(@"C:\Example\Projects\Fix3", trace.ProjectPath);
        // A plain reply turn with no plan tool leaves the plan alone.
        File.AppendAllLines(path, [Json(User("t3", "再继续", -10))]);
        Assert.Equal(new[] { "completed", "in_progress", "pending" }, Statuses(WorkMonitorParsing.Claude(path, includeDispatches: false)));
        // A new non-empty item list replaces it.
        File.AppendAllLines(path, [Json(Plan("p3", -5, new { items = Items("pending", "pending") }))]);
        Assert.Equal(new[] { "pending", "pending" }, Statuses(WorkMonitorParsing.Claude(path, includeDispatches: false)));
        // A plan that was already finished is gone when the next turn starts.
        File.AppendAllLines(path, [Json(Plan("p4", -4, new { done = new[] { 1, 2 } })), Json(User("t4", "下一件事", -3))]);
        var finished = WorkMonitorParsing.Claude(path, includeDispatches: false);
        Assert.Empty(finished.Plan); Assert.Equal("t4", finished.Turn);
    }

    [Fact]
    public void TheCarriedPlanSurvivesARestartFromTheCheckpoint()
    {
        using var f = new ServiceFiles(); var (transcript, paths, _) = LongTranscriptTests.ClaudeFixture(f);
        File.AppendAllLines(transcript, [Json(User("continue", "继续", -2)), Json(Plan("toolu-after", -1, new { advance = true }))]);
        var first = new WorkMonitorCollector(paths, _ => true); var before = Assert.Single(first.Read().Tasks); first.Flush();
        Assert.Equal(new[] { "completed", "completed", "completed", "in_progress", "pending" }, before.Plan.Select(p => p.Status));
        Assert.Equal("continue", before.Turn);
        var second = new WorkMonitorCollector(paths, _ => true); var after = Assert.Single(second.Read().Tasks);
        Assert.Equal(before.Plan, after.Plan); Assert.Equal(before.Turn, after.Turn); Assert.Equal(before.ModelId, after.ModelId);
        Assert.True(second.TranscriptBytesRead < 64 * 1024, "restart rescanned " + second.TranscriptBytesRead);
    }

    // ---- 2. plan numbers start at 1 ----
    [Fact]
    public void PlanNumbersInDoneAndStartAreOneBasedAndOutOfRangeNumbersAreIgnored()
    {
        using var f = new ServiceFiles();
        var path = Lines(f, "numbers.jsonl", User("t", "任务", -30), Plan("p", -20, new { items = Items("pending", "pending", "pending", "pending") }),
            Plan("q", -10, new { done = new[] { 2 }, start = 4 }));
        Assert.Equal(new[] { "pending", "completed", "pending", "in_progress" }, Statuses(WorkMonitorParsing.Claude(path, includeDispatches: false)));
        File.AppendAllLines(path, [Json(Plan("r", -5, new { done = new[] { 0, 9 }, start = 5 })), Json(Plan("s", -4, new { done = new[] { 1 } }))]);
        Assert.Equal(new[] { "completed", "completed", "pending", "in_progress" }, Statuses(WorkMonitorParsing.Claude(path, includeDispatches: false)));
    }

    // ---- 3. a background agent is running until its notification says otherwise ----
    private static object Launch(string call, int seconds) =>
        new { type = "user", uuid = "l" + call, timestamp = At(seconds), toolUseResult = new { isAsync = true, status = "async_launched", agentId = "agent-" + call, resolvedModel = "claude-sonnet-5-5" },
            message = new { content = new[] { new { type = "tool_result", tool_use_id = call } } } };
    private static object Notice(string call, string status, int seconds) =>
        new { type = "queue-operation", operation = "enqueue", timestamp = At(seconds), content = $"<task-notification>\n<task-id>x</task-id>\n<tool-use-id>{call}</tool-use-id>\n<output-file>secret-path</output-file>\n<status>{status}</status>\n<summary>PRIVATE-SUMMARY</summary>\n</task-notification>" };
    private static object Agent(string call, int seconds) =>
        new { type = "assistant", uuid = "g" + call, timestamp = At(seconds), message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = call, name = "Agent", input = new { description = "做事", subagent_type = "worker" } } } } };

    private static WorkMonitorSpawn Spawn(string path, string call)
    {
        // The streaming scanner is the live path: its byte pre-filter must let queue-operation lines through.
        var trace = new WorkTranscript(false).Read(path, true, null, null, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(trace.Spawns.Select(s => s.State), WorkMonitorParsing.Claude(path, includeDispatches: false).Spawns.Select(s => s.State));
        return trace.Spawns.Single(s => s.Call == call);
    }

    [Theory]
    [InlineData("completed", WorkStatus.EndedAgent)]
    [InlineData("failed", WorkStatus.ErrorAgent)]
    [InlineData("killed", WorkStatus.AbortedAgent)]
    [InlineData("stopped", WorkStatus.AbortedAgent)]
    public void ALaunchedBackgroundAgentRunsUntilItsTaskNotificationSetsTheFinalState(string status, string expected)
    {
        using var f = new ServiceFiles();
        var path = Lines(f, "agent.jsonl", User("t", "任务", -60), Agent("toolu_a", -50), Launch("toolu_a", -49), Agent("toolu_b", -48), Launch("toolu_b", -47));
        var running = Spawn(path, "toolu_a"); Assert.Equal(WorkStatus.Running, running.State); Assert.Null(running.EndedAt); Assert.Equal("agent-toolu_a", running.Child);
        File.AppendAllLines(path, [Json(new { type = "api-request-blob", timestamp = At(-30), body = Json(Notice("toolu_a", "completed", -31)) }), Json(Notice("toolu_zzz", "completed", -29))]);
        Assert.Equal(WorkStatus.Running, Spawn(path, "toolu_a").State);
        File.AppendAllLines(path, [Json(Notice("toolu_a", status, -20))]);
        var done = Spawn(path, "toolu_a"); Assert.Equal(expected, done.State); Assert.NotNull(done.EndedAt);
        Assert.Equal(WorkStatus.Running, Spawn(path, "toolu_b").State);
        // Woken again and notified again: the last notification wins.
        File.AppendAllLines(path, [Json(Notice("toolu_a", status == "completed" ? "failed" : "completed", -10))]);
        Assert.Equal(status == "completed" ? WorkStatus.ErrorAgent : WorkStatus.EndedAgent, Spawn(path, "toolu_a").State);
    }

    [Fact]
    public void ANotificationIsNotStoredBeyondTheIdAndStatusAndFinishedAgentsAreDoneInTheDivision()
    {
        using var f = new ServiceFiles(); var cli = Guid.NewGuid().ToString();
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName; var runtime = Directory.CreateDirectory(f.FilePath("runtime")).FullName;
        var project = Directory.CreateDirectory(f.FilePath("projects/P")).FullName; var transcript = Path.Combine(project, cli + ".jsonl");
        File.WriteAllLines(transcript, new[] { User("t", "任务", -60), Agent("toolu_a", -50), Launch("toolu_a", -49), Notice("toolu_a", "completed", -20) }.Select(Json));
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), Json(new { sessionId = "manager", cliSessionId = cli, title = "管理者", cwd = @"C:\Example\Projects\Fix3", lastActivityAt = DateTimeOffset.UtcNow }));
        File.WriteAllText(Path.Combine(runtime, "live.json"), Json(new { sessionId = cli, hostSessionId = "manager", pid = 5, status = "busy", statusUpdatedAt = DateTimeOffset.UtcNow }));
        var missing = f.FilePath("missing");
        var paths = new WorkMonitorPaths(missing, metadata, runtime, f.FilePath("projects"), missing, "") { TraceCache = f.FilePath("trace.json"), DispatchCache = f.FilePath("dispatch.json") };
        var collector = new WorkMonitorCollector(paths, _ => true); var snapshot = collector.Read(); collector.Flush();
        var agent = Assert.Single(snapshot.Tasks, t => t.Key.Contains(":call:"));
        Assert.Equal(WorkStatus.EndedAgent, agent.Status); Assert.NotNull(agent.EndedAt);
        var group = Assert.Single(WorkDivision.Build(snapshot, DateTimeOffset.UtcNow));
        Assert.Equal(WorkStatus.Done, Assert.Single(group.Assignments).Status);
        var saved = File.ReadAllText(paths.TraceCache!) + File.ReadAllText(paths.DispatchCache!);
        Assert.DoesNotContain("PRIVATE-SUMMARY", saved); Assert.DoesNotContain("secret-path", saved);
        var restarted = Assert.Single(new WorkMonitorCollector(paths, _ => true).Read().Tasks, t => t.Key.Contains(":call:"));
        Assert.Equal(WorkStatus.EndedAgent, restarted.Status);
    }

    // ---- 4. a long rollout that ended long ago still knows its model, effort and start ----
    [Fact]
    public void AnOldLongRolloutOutsideTheTailWindowReadsModelEffortStartAndEndFromItsHeadOnce()
    {
        using var f = new ServiceFiles(); var rollout = LongTranscriptTests.Rollout(f, "old.jsonl", DateTimeOffset.UtcNow.AddHours(-3));
        File.AppendAllLines(rollout, [Json(new { type = "event_msg", timestamp = At(-7000), payload = new { type = "task_complete", turn_id = "long-turn" } })]);
        File.SetLastWriteTimeUtc(rollout, DateTime.UtcNow.AddHours(-2));
        Assert.True(new FileInfo(rollout).Length > 5 * 1024 * 1024);
        var paths = LongTranscriptTests.CodexPaths(f, rollout);
        var first = new WorkMonitorCollector(paths); var task = Assert.Single(first.Read().Tasks); first.Flush();
        Assert.Equal("gpt-6.1-sol", task.ModelId); Assert.True(task.ModelObserved); Assert.Equal("high", task.Effort);
        Assert.NotNull(task.StartedAt); Assert.NotNull(task.EndedAt); Assert.Equal(WorkStatus.Ended, task.Status);
        Assert.True(first.TranscriptBytesRead < 3 * 1024 * 1024, "read " + first.TranscriptBytesRead);
        var second = new WorkMonitorCollector(paths); var again = Assert.Single(second.Read().Tasks);
        Assert.Equal(task.ModelId, again.ModelId); Assert.Equal(task.StartedAt, again.StartedAt); Assert.Equal(task.EndedAt, again.EndedAt);
        Assert.True(second.TranscriptBytesRead < 64 * 1024, "restart reread " + second.TranscriptBytesRead);
    }

    [Fact]
    public void ReadingTheHeadIsBoundedAndTakesOnlyTheFirstTurnFacts()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("head.jsonl");
        using (var writer = new StreamWriter(path))
        {
            writer.WriteLine(Json(new { type = "session_meta", timestamp = At(-100), payload = new { cwd = @"C:\Example\P", timestamp = At(-100) } }));
            writer.WriteLine(Json(new { type = "event_msg", timestamp = At(-99), payload = new { type = "task_started", turn_id = "one" } }));
            for (var i = 0; i < 400; i++) writer.WriteLine(Json(new { type = "response_item", timestamp = At(-98), payload = new { type = "function_call_output", call_id = "c" + i, output = new string('x', 2000) } }));
            writer.WriteLine(Json(new { type = "turn_context", timestamp = At(-90), payload = new { turn_id = "one", model = "late-model", effort = "low" } }));
        }
        // The turn_context lies beyond 512 KB: it must not be read (and the read must stay bounded).
        Assert.True(new FileInfo(path).Length > WorkMonitorParsing.HeadBytes);
        var head = WorkMonitorParsing.ReadCodexHead(path, CancellationToken.None);
        Assert.DoesNotContain(head, r => JsonSerializer.Serialize(r).Contains("late-model"));
        Assert.Equal(2, head.Count);
    }

    // ---- 5. every window has a name ----
    [Fact]
    public void EveryWindowHasATitleForScreenReadersAndAutomation()
    {
        var src = Path.Combine(RepoRoot(), "src", "AiKeypad");
        // Window titles are wording, so they come from the resource table: a XAML window sets its Title from its code-behind.
        foreach (var xaml in Directory.GetFiles(src, "*.xaml").Where(x => File.ReadAllText(x).Contains("<Window ")))
            Assert.Contains("Title = Loc.Get(\"", File.ReadAllText(xaml + ".cs"));
        // A window class declared only in code (no .xaml beside it) must set Title itself.
        foreach (var code in Directory.GetFiles(src, "*.cs").Where(c => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(c), @"class \w+ : Window\b")))
            if (!File.Exists(code.Replace(".xaml.cs", ".xaml")) || !code.EndsWith(".xaml.cs"))
                Assert.Contains("Title = Loc.Get(\"", File.ReadAllText(code));
        Assert.Contains("Title = Loc.Get(\"launcher.title\")", File.ReadAllText(Path.Combine(src, "LauncherWindow.cs")));
    }
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build.ps1"))) directory = directory.Parent;
        return directory!.FullName;
    }
}
