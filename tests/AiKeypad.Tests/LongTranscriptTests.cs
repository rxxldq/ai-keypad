using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

// Facts written once near the start of a long transcript must survive the 2 MiB tail window.
public sealed class LongTranscriptTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal const string PlanMarker = "PRIVATE-PLAN-TEXT-MARKER";
    internal const string TaskMarker = "PRIVATE-TASK-TEXT-MARKER";
    internal static string Json(object value) => JsonSerializer.Serialize(value);
    internal static string Stamp(int seconds = 0) => DateTimeOffset.UtcNow.AddSeconds(seconds).ToString("O");
    internal static void Filler(StreamWriter writer, int megabytes, Func<int, string> line)
    {
        for (var i = 0; writer.BaseStream.Length < megabytes * 1024L * 1024; i++) { writer.WriteLine(line(i)); writer.Flush(); }
    }
    internal static string Pad(int i) => Json(new { timestamp = Stamp(), type = "response_item", payload = new { type = "function_call_output", call_id = "c" + i, output = new string('x', 2000) } });

    internal static string Rollout(ServiceFiles f, string name, DateTimeOffset start, bool model = true)
    {
        var path = f.FilePath(name);
        using var writer = new StreamWriter(path);
        writer.WriteLine(Json(new { type = "session_meta", timestamp = start.ToString("O"), payload = new { cwd = @"C:\Example\P", timestamp = start.ToString("O") } }));
        writer.WriteLine(Json(new { type = "event_msg", timestamp = Stamp(), payload = new { type = "task_started", turn_id = "long-turn" } }));
        if (model) writer.WriteLine(Json(new { type = "turn_context", timestamp = Stamp(), payload = new { turn_id = "long-turn", model = "gpt-6.1-sol", effort = "high" } }));
        writer.WriteLine(Json(new { type = "event_msg", timestamp = Stamp(), payload = new { type = "user_message", message = TaskMarker } }));
        writer.WriteLine(Json(new { type = "response_item", timestamp = Stamp(), payload = new { type = "function_call", name = "update_plan", call_id = "plan", turn_id = "long-turn", arguments = Json(new { plan = new[] { new { step = PlanMarker + "-1", status = "completed" }, new { step = PlanMarker + "-2", status = "in_progress" }, new { step = PlanMarker + "-3", status = "pending" } } }) } }));
        Filler(writer, 6, Pad);
        writer.WriteLine(Json(new { type = "response_item", timestamp = Stamp(), payload = new { type = "function_call", name = "exec_command", call_id = "tail", arguments = "{}" } }));
        return path;
    }
    internal static WorkMonitorPaths CodexPaths(ServiceFiles f, string rollout, string model = "")
    {
        var db = f.Database("long-codex.sqlite", "CREATE TABLE threads(id TEXT,title TEXT,name TEXT,cwd TEXT,model TEXT,reasoning_effort TEXT,source TEXT,rollout_path TEXT,recency_at_ms INTEGER); CREATE TABLE thread_spawn_edges(parent_thread_id TEXT,child_thread_id TEXT,status TEXT);" +
            $"INSERT INTO threads VALUES('long','长任务','worker',@cwd,'{model}','','exec','{rollout.Replace("'", "''")}',{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()});".Replace("@cwd", "'C:\\Example\\P'"));
        var missing = f.FilePath("missing");
        return new(db, missing, missing, missing, missing, missing) { TraceCache = f.FilePath("trace-cache.json"), DispatchCache = f.FilePath("dispatch-cache.json") };
    }

    [Fact]
    public void LongCodexRolloutKeepsModelEffortSessionStartAndPlanFromBeforeTheTailWindow()
    {
        using var f = new ServiceFiles(); var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var rollout = Rollout(f, "long.jsonl", start);
        Assert.True(new FileInfo(rollout).Length > 5 * 1024 * 1024);
        var collector = new WorkMonitorCollector(CodexPaths(f, rollout));
        var task = Assert.Single(collector.Read().Tasks);
        Assert.Equal("gpt-6.1-sol", task.ModelId); Assert.True(task.ModelObserved); Assert.Equal("high", task.Effort);
        Assert.Equal(WorkStatus.Running, task.Status); Assert.NotNull(task.SessionStartedAt); Assert.Equal(3, task.Plan.Count);
        Assert.Equal(PlanMarker + "-2", task.Plan[1].Content);
        output.WriteLine($"file={new FileInfo(rollout).Length} read={collector.TranscriptBytesRead}");
    }

    [Fact]
    public void LongCodexCheckpointSurvivesRestartWithoutRescanOrPersistingText()
    {
        using var f = new ServiceFiles(); var rollout = Rollout(f, "long.jsonl", DateTimeOffset.UtcNow.AddMinutes(-5));
        var paths = CodexPaths(f, rollout);
        var first = new WorkMonitorCollector(paths); var before = Assert.Single(first.Read().Tasks); first.Flush();
        var saved = File.ReadAllText(paths.TraceCache!);
        Assert.DoesNotContain(PlanMarker, saved); Assert.DoesNotContain(TaskMarker, saved); Assert.DoesNotContain("长任务", saved);
        var second = new WorkMonitorCollector(paths); var after = Assert.Single(second.Read().Tasks);
        Assert.Equal(before.ModelId, after.ModelId); Assert.Equal(before.Effort, after.Effort); Assert.Equal(before.SessionStartedAt, after.SessionStartedAt);
        Assert.Equal(before.Plan, after.Plan); Assert.Equal(before.TaskTitle, after.TaskTitle); Assert.Equal(before.Status, after.Status);
        Assert.True(second.TranscriptBytesRead < 64 * 1024, "restart rescanned " + second.TranscriptBytesRead);
        File.AppendAllText(rollout, Json(new { type = "event_msg", timestamp = Stamp(), payload = new { type = "task_complete", turn_id = "long-turn" } }) + "\n");
        var finished = Assert.Single(second.Read().Tasks);
        Assert.Equal(WorkStatus.Ended, finished.Status); Assert.Equal("gpt-6.1-sol", finished.ModelId);
        Assert.True(second.TranscriptBytesRead < 128 * 1024);
    }

    [Fact]
    public void ReplacedRolloutIsNotRestoredFromAnOldCheckpoint()
    {
        using var f = new ServiceFiles(); var rollout = Rollout(f, "long.jsonl", DateTimeOffset.UtcNow.AddMinutes(-5));
        var paths = CodexPaths(f, rollout); var first = new WorkMonitorCollector(paths); Assert.Equal("gpt-6.1-sol", Assert.Single(first.Read().Tasks).ModelId); first.Flush();
        var replacement = f.FilePath("replacement.jsonl"); File.WriteAllText(replacement, Json(new { type = "event_msg", timestamp = Stamp(), payload = new { type = "task_started", turn_id = "other" } }) + "\n");
        File.Move(replacement, rollout, true);
        var task = Assert.Single(new WorkMonitorCollector(paths).Read().Tasks);
        Assert.False(task.ModelObserved); Assert.Empty(task.Plan);
    }

    internal static object ClaudeAssistant(string id, string time, object input, string name = "mcp__ccd_turn__update_plan", string type = "assistant") =>
        new { type, timestamp = time, cwd = @"C:\Example\Projects\Long", uuid = "u" + id, message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id, name, input } } } };
    internal static (string Transcript, WorkMonitorPaths Paths, string Cli) ClaudeFixture(ServiceFiles f, bool duplicateHead = true)
    {
        var cli = Guid.NewGuid().ToString(); var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName; var runtime = Directory.CreateDirectory(f.FilePath("runtime")).FullName;
        var project = Directory.CreateDirectory(f.FilePath("projects/P")).FullName; var transcript = Path.Combine(project, cli + ".jsonl");
        File.WriteAllText(Path.Combine(metadata, "local_long.json"), Json(new { sessionId = "manager", cliSessionId = cli, title = "管理者", cwd = @"C:\Example\Projects\Long", lastActivityAt = DateTimeOffset.UtcNow }));
        File.WriteAllText(Path.Combine(runtime, "live.json"), Json(new { sessionId = cli, hostSessionId = "manager", pid = 5, status = "busy", statusUpdatedAt = DateTimeOffset.UtcNow }));
        var items = new[] { "一", "二", "三", "四", "五" }.Select((c, i) => new { content = PlanMarker + c, status = i == 0 ? "in_progress" : "pending" }).ToArray();
        var head = Json(ClaudeAssistant("toolu-plan", Stamp(-60), new { items, scope = "turn" }));
        using (var writer = new StreamWriter(transcript))
        {
            writer.WriteLine(Json(new { type = "user", uuid = "turn-long", timestamp = Stamp(-70), cwd = @"C:\Example\Projects\Long", message = new { role = "user", content = TaskMarker } }));
            writer.WriteLine(head);
            // The blob embeds the whole history, including an older plan, and must never be replayed.
            Filler(writer, 3, i => Json(new { type = "api-request-blob", timestamp = Stamp(), body = Json(new[] { ClaudeAssistant("toolu-old", Stamp(-90), new { items = new[] { new { content = "旧计划", status = "pending" } } }) }) + new string('y', 3000) }));
            if (duplicateHead) writer.WriteLine(head);
            Filler(writer, 9, i => Json(new { type = "user", uuid = "r" + i, timestamp = Stamp(), message = new { content = new object[] { new { type = "tool_result", tool_use_id = "t" + i, content = new string('z', 2000) } } } }));
            writer.WriteLine(Json(ClaudeAssistant("toolu-advance", Stamp(-3), new { advance = true })));
            writer.WriteLine(Json(ClaudeAssistant("toolu-done", Stamp(-2), new { done = new[] { 2 }, start = 3 })));
            writer.WriteLine(Json(new { type = "assistant", cwd = @"C:\Example\Projects\Long", uuid = "no-time", message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "toolu-untimed", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content = "无时间戳不得生效", status = "pending" } } } } } } }));
        }
        var missing = f.FilePath("missing");
        return (transcript, new(missing, metadata, runtime, f.FilePath("projects"), missing, missing) { TraceCache = f.FilePath("trace-cache.json"), DispatchCache = f.FilePath("dispatch-cache.json") }, cli);
    }

    [Fact]
    public void LongClaudeTranscriptKeepsPlanFromTheHeadAppliesOperationsAndIgnoresBlobsDuplicatesAndUntimedLines()
    {
        using var f = new ServiceFiles(); var (transcript, paths, _) = ClaudeFixture(f);
        Assert.True(new FileInfo(transcript).Length > 8 * 1024 * 1024);
        var collector = new WorkMonitorCollector(paths, _ => true); var task = Assert.Single(collector.Read().Tasks);
        Assert.Equal(new[] { "completed", "completed", "in_progress", "pending", "pending" }, task.Plan.Select(p => p.Status));
        Assert.Equal(PlanMarker + "三", task.Plan[2].Content);
        Assert.Equal("claude-opus-5-5", task.ModelId); Assert.True(task.ModelObserved); Assert.Equal("turn-long", task.Turn);
        var group = Assert.Single(WorkDivision.Build(new([task], [], [], DateTimeOffset.UtcNow), DateTimeOffset.UtcNow));
        Assert.Equal(2, group.PlanDone); Assert.Equal(5, group.PlanTotal);
    }

    [Fact]
    public void LongClaudeCheckpointSurvivesRestartWithoutRescanOrPersistingText()
    {
        using var f = new ServiceFiles(); var (transcript, paths, _) = ClaudeFixture(f);
        var first = new WorkMonitorCollector(paths, _ => true); var before = Assert.Single(first.Read().Tasks); first.Flush();
        var saved = File.ReadAllText(paths.TraceCache!);
        Assert.DoesNotContain(PlanMarker, saved); Assert.DoesNotContain(TaskMarker, saved); Assert.DoesNotContain("管理者", saved);
        var second = new WorkMonitorCollector(paths, _ => true); var after = Assert.Single(second.Read().Tasks);
        Assert.Equal(before.Plan, after.Plan); Assert.Equal(before.ModelId, after.ModelId); Assert.Equal(before.Turn, after.Turn); Assert.Equal(before.TaskTitle, after.TaskTitle);
        Assert.True(second.TranscriptBytesRead < 64 * 1024, "restart rescanned " + second.TranscriptBytesRead);
        File.AppendAllText(transcript, Json(ClaudeAssistant("toolu-next", Stamp(), new { advance = true })) + "\n");
        var next = Assert.Single(second.Read().Tasks);
        Assert.Equal(new[] { "completed", "completed", "completed", "in_progress", "pending" }, next.Plan.Select(p => p.Status));
    }

    [Fact]
    public void FirstClaudeScanSharesOneReadBetweenTheCheckpointAndDispatchEvidence()
    {
        using var f = new ServiceFiles(); var (transcript, paths, _) = ClaudeFixture(f);
        File.AppendAllText(transcript, Json(new { type = "assistant", timestamp = Stamp(), cwd = f.Root, message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "dispatch-1", name = "Bash", input = new { command = "codex exec -m gpt-6.1-sol task.md" } } } } }) + "\n");
        var collector = new WorkMonitorCollector(paths, _ => true); var task = Assert.Single(collector.Read().Tasks);
        Assert.Single(task.Dispatches);
        var length = new FileInfo(transcript).Length;
        Assert.InRange(collector.TranscriptBytesRead + collector.DispatchBytesRead, length, length + 64 * 1024);
    }

    [Fact]
    public void UntimedAssistantLinesAndRepeatedToolUseIdsDoNotChangeTheProjection()
    {
        Assert.Null(WorkMonitorParsing.ClaudeProjection(JsonSerializer.SerializeToElement(new { type = "assistant", message = new { model = "m", content = new object[] { } } })));
        Assert.Null(WorkMonitorParsing.ClaudeProjection(JsonSerializer.SerializeToElement(new { type = "api-request-blob", timestamp = Stamp() })));
        using var f = new ServiceFiles(); var path = f.FilePath("repeat.jsonl");
        var use = new { type = "assistant", timestamp = Stamp(), cwd = f.Root, message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "same", name = "Bash", input = new { command = "codex exec -m first-model" } } } } };
        var later = new { type = "assistant", timestamp = Stamp(5), cwd = f.Root, message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "same", name = "Bash", input = new { command = "codex exec -m second-model" } } } } };
        File.WriteAllLines(path, [Json(use), Json(use), Json(later)]);
        var evidence = Assert.Single(new DispatchScanner().Read(path, default)); Assert.Equal("first-model", evidence.Model);
    }

    [Fact]
    public void RolloutWithoutAnyModelRecordIsPairedByTheThreadTableModelAsInferred()
    {
        var now = DateTimeOffset.UtcNow;
        WorkMonitorTask Codex(string id, string model = "gpt-6.1-sol") => new("Codex:" + id, "Codex", id, "t", @"C:\Example\P", "", "", "", WorkStatus.Running, "", "turn", now, [])
        { ModelId = model, ModelObserved = false, StartedAt = now.AddSeconds(-4), SessionStartedAt = now.AddSeconds(-5), ProjectPath = @"C:\Example\P" };
        var manager = new WorkMonitorTask("Claude:m", "Claude", "m", "管理者", @"C:\Example\P", "", "", "", WorkStatus.Running, "", "turn", now, [])
        { ModelId = "claude-opus-5-5", ModelObserved = true, StartedAt = now.AddMinutes(-5), ProjectPath = @"C:\Example\P", Dispatches = [new("d", now.AddSeconds(-10), "", @"C:\Example\P", "gpt-6.1-sol", "", "")] };
        var group = Assert.Single(WorkDivision.Build(new([manager, Codex("w")], [], [], now), now));
        var assignment = Assert.Single(group.Assignments); Assert.Equal(WorkLink.Inferred, assignment.Link);
        Assert.Equal(2, WorkDivision.Build(new([manager, Codex("w", "other-model")], [], [], now), now).Length);
        Assert.Equal(3, WorkDivision.Build(new([manager, Codex("w"), Codex("x")], [], [], now), now).Length);
    }

    [Fact]
    public void DispatchParsingExpandsOnlySimpleAssignmentsFromTheSameCommand()
    {
        var time = DateTimeOffset.UtcNow;
        var direct = DispatchReader.Parse("C=/c/Users/x/AppData/codex.exe\n\"$C\" exec -m gpt-6.1-sol -C /d/p -", @"C:\Example\P", "a", time);
        Assert.Equal("gpt-6.1-sol", direct?.Model);
        Assert.Equal("gpt-6.1-sol", DispatchReader.Parse("C='/c/bin/codex.exe'; \"${C}\" exec -m gpt-6.1-sol -", @"C:\Example\P", "b", time)?.Model);
        Assert.Equal("gpt-6.1-sol", DispatchReader.Parse("$C = 'C:\\Example\\bin\\codex.exe'\n& $C exec -m gpt-6.1-sol -", @"C:\Example\P", "c", time)?.Model);
        Assert.Null(DispatchReader.Parse("\"$C\" exec -m gpt-6.1-sol -", @"C:\Example\P", "d", time));
        Assert.Null(DispatchReader.Parse("C=$(which codex)\n\"$C\" exec -m gpt-6.1-sol -", @"C:\Example\P", "e", time));
        Assert.Null(DispatchReader.Parse("C=/c/bin/other.exe\n\"$C\" exec -m gpt-6.1-sol -", @"C:\Example\P", "f", time));
    }
}
