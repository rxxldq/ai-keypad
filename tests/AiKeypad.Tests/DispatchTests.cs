using System.Text.Json;
using System.IO;
using System.Diagnostics;
using AiKeypad;

namespace AiKeypad.Tests;

public sealed class DispatchTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static WorkMonitorTask Task(string host, string id) => new(host + ":" + id, host, id, "对话", @"C:\Example\project", "", "", "", WorkStatus.Running, "", "turn", Now, [])
    { ModelId = "gpt-8.9-nebula", ModelObserved = true, StartedAt = Now.AddMinutes(-2), SessionStartedAt = Now.AddSeconds(-5), ProjectPath = @"C:\Example\project" };
    [Fact]
    public void ShellProjectionRetainsOnlyEvidenceAndReadsHeading()
    {
        using var f = new ServiceFiles();
        File.WriteAllText(f.FilePath("task.md"), "# 任务卡 51：补全分工\nPRIVATE_BODY");
        f.Json("card.json", new { taskId = "task-51" });
        var id = Guid.NewGuid().ToString();
        var commands = new[] { $"& 'C:/Example/bin/codex.exe' exec resume {id} -C '{f.Root}' -m gpt-8.9-nebula task.md PRIVATE_SECRET", "node route-task.cjs card.json" };
        var records = new object[] {
            new { type = "user", uuid = "turn", timestamp = Now.AddMinutes(-1), message = new { content = "最新一轮任务" } },
            new { type = "assistant", cwd = f.Root, timestamp = Now, message = new { model = "claude-fable-5-2", content = commands.Select((command, i) => new { type = "tool_use", id = "call" + i, name = i == 0 ? "Bash" : "PowerShell", input = new { command, run_in_background = true } }).ToArray() } }
        };
        var path = f.FilePath("trace.jsonl"); File.WriteAllText(path, string.Join("\n", records.Select(r => JsonSerializer.Serialize(r))) + "\n");
        var trace = WorkMonitorParsing.Claude(path);
        Assert.Equal(id, trace.Dispatches[0].ThreadId); Assert.Equal("补全分工", trace.Dispatches[0].What);
        Assert.Equal("task-51", trace.Dispatches[1].TaskId); Assert.Equal("最新一轮任务", trace.What);
        Assert.DoesNotContain("PRIVATE_SECRET", JsonSerializer.Serialize(trace));
        Assert.DoesNotContain("PRIVATE_BODY", JsonSerializer.Serialize(trace));
    }
    [Fact]
    public void LatestResumeOwnsThreadAndRouteAndSuppressesUnprovedDuplicate()
    {
        var worker = Task("Codex", Guid.NewGuid().ToString()) with { TaskId = "task-51" };
        var old = Task("Claude", "old") with { Dispatches = [new("a", Now.AddSeconds(-50), worker.Id, "", "", "", "")] };
        var manager = Task("Claude", "new") with { Dispatches = [new("b", Now.AddSeconds(-40), worker.Id, "", "", "", "任务卡工作"), new("r", Now.AddSeconds(-45), "", "", "", "task-51", "")] };
        var route = new WorkMonitorRoute("r", @"C:\Example\other", "task-51", "p", "implementation", "codex", worker.ModelId, "high", "READY", "", Now.AddMinutes(-3));
        var groups = WorkDivision.Build(new([old, manager, worker], [route], [], Now), Now);
        var group = groups.Single(g => g.Key == manager.Key);
        Assert.Single(group.Assignments); Assert.Equal(WorkLink.Confirmed, group.Assignments[0].Link); Assert.Equal("任务卡工作", group.Assignments[0].What);
        Assert.DoesNotContain(groups, g => g.Key == worker.Key || g.IsUnassigned);
        var otherTask = WorkDivision.Build(new([manager, worker with { TaskId = "different-task" }], [route], [], Now), Now);
        Assert.Equal(2, Assert.Single(otherTask).Assignments.Length);
    }
    [Fact]
    public void InitialExecNeedsUniqueSessionStartDirectoryAndModel()
    {
        var manager = Task("Claude", "manager") with { Dispatches = [new("exec", Now.AddSeconds(-10), "", @"C:\Example\project", "gpt-8.9-nebula", "", "")] };
        var worker = Task("Codex", "worker");
        var result = WorkDivision.Build(new([manager, worker], [], [], Now), Now);
        Assert.Equal(WorkLink.Inferred, Assert.Single(Assert.Single(result).Assignments).Link);
        Assert.Equal(3, WorkDivision.Build(new([manager, worker, worker with { Key = "Codex:another", Id = "another" }], [], [], Now), Now).Length);
        Assert.Equal(2, WorkDivision.Build(new([manager, worker with { SessionStartedAt = Now.AddSeconds(-11) }], [], [], Now), Now).Length);
        Assert.Equal(2, WorkDivision.Build(new([manager, worker with { ProjectPath = @"C:\Example\different" }], [], [], Now), Now).Length);
        Assert.Equal(2, WorkDivision.Build(new([manager, worker with { ModelId = "another" }], [], [], Now), Now).Length);
    }
    [Theory]
    [InlineData("gpt-6.1-sol", "GPT-6.1 Sol")]
    [InlineData("claude-fable-5-2", "Fable 5.2")]
    [InlineData("gpt-8.9-nebula", "GPT-8.9 Nebula")]
    [InlineData("unrecognized", "unrecognized")]
    public void FutureModelsNeedNoLookupTable(string id, string expected) => Assert.Equal(expected, WorkDivision.ModelName(id));
    [Fact]
    public void CodexUsesLatestUserAndUnownedRoutesAreMarkedForDetailOnly()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("codex.jsonl");
        File.WriteAllText(path, string.Join("\n", new object[] {
            new { type = "session_meta", timestamp = Now.AddMinutes(-3), payload = new { cwd = f.Root } },
            new { type = "event_msg", payload = new { type = "user_message", message = "最初标题" } },
            new { type = "event_msg", payload = new { type = "user_message", message = "最新任务\n第二行" } }
        }.Select(r => JsonSerializer.Serialize(r))) + "\n");
        Assert.Equal("最新任务", WorkMonitorParsing.Codex(path, Now).What);
        var route = new WorkMonitorRoute("r", "", "未归属", "", "", "", "", "", "READY", "", Now);
        Assert.True(Assert.Single(WorkDivision.Build(new([], [route], [], Now), Now)).IsUnassigned);
    }
    [Fact]
    public void CachedDispatchSurvivesWhenItsOriginalLineLeavesTailWindow()
    {
        using var f = new ServiceFiles(); var cli = Guid.NewGuid().ToString(); var thread = Guid.NewGuid().ToString();
        var metadata = f.FilePath("metadata"); var runtime = f.FilePath("runtime"); var projects = f.FilePath("projects");
        Directory.CreateDirectory(metadata); Directory.CreateDirectory(runtime); Directory.CreateDirectory(Path.Combine(projects, "P"));
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), JsonSerializer.Serialize(new { sessionId = "manager", cliSessionId = cli, title = "经理对话", cwd = f.Root, lastActivityAt = Now }));
        File.WriteAllText(Path.Combine(runtime, "r.json"), JsonSerializer.Serialize(new { sessionId = cli, hostSessionId = "manager", pid = 7, status = "busy", statusUpdatedAt = Now }));
        var path = Path.Combine(projects, "P", cli + ".jsonl");
        var user = JsonSerializer.Serialize(new { type = "user", uuid = "turn", timestamp = Now, message = new { content = "最近任务" } });
        var dispatch = JsonSerializer.Serialize(new { type = "assistant", timestamp = Now, cwd = f.Root, message = new { model = "claude-fable-5-2", content = new[] { new { type = "tool_use", id = "call", name = "Bash", input = new { command = "codex exec resume " + thread } } } } });
        File.WriteAllText(path, user + "\n" + dispatch + "\n");
        var missing = f.FilePath("missing"); var collector = new WorkMonitorCollector(new(missing, metadata, runtime, projects, missing, missing), _ => true);
        Assert.Equal(thread, Assert.Single(Assert.Single(collector.Read().Tasks).Dispatches).ThreadId);
        File.AppendAllText(path, new string('x', WorkMonitorJson.MaxBytes + 100) + "\n" + user + "\n" + JsonSerializer.Serialize(new { type = "assistant", timestamp = Now, message = new { model = "claude-fable-5-2", content = Array.Empty<object>() } }) + "\n");
        Assert.Equal(thread, Assert.Single(Assert.Single(collector.Read().Tasks).Dispatches).ThreadId);
    }

    [Fact]
    public void ColdCollectorConnectsDistantDispatchWithHeredocAndForeignWorkingDirectory()
    {
        using var f = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var root = Directory.CreateDirectory(f.FilePath("work")).FullName;
        var docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
        var claudeCwd = Directory.CreateDirectory(f.FilePath("claude")).FullName;
        const string heading = "把定稿界面接进正式程序（私有版）";
        File.WriteAllText(Path.Combine(docs, "job-5.md"), "# 任务卡 5：" + heading);
        File.WriteAllText(Path.Combine(docs, "input.txt"), "新的任务卡。完整阅读并只执行 docs/job-5.md（含附件）");
        File.WriteAllText(Path.Combine(docs, "route.json"), """{"taskId":"fixture-task"}""");
        var msys = "/" + char.ToLowerInvariant(root[0]) + root[2..].Replace('\\', '/');
        var command = $"""
            cat > docs/input.txt <<'END_INPUT'
            l'amour “codex” -m misleading -C unrelated
            codex exec -m fake -C /c/elsewhere
            {new string('h', 16000)}
            END_INPUT
            node C:/Example/tools/route-task.cjs '{msys}/docs/route.json'
            /c/Users/fixture/AppData/Local/OpenAI/Codex/bin/hash/codex.exe exec -m gpt-6.1-sol -c model_reasoning_effort='"high"' -s workspace-write --add-dir 'C:\Example\sdk' -C '{root}' --color never -i "$D\\a.png" -o docs/report.md - < docs/input.txt > docs/run.log 2>&1; echo "exit $?"
            """;
        var cli = Guid.NewGuid().ToString();
        var thread = Guid.NewGuid().ToString();
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var runtime = Directory.CreateDirectory(f.FilePath("runtime")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllText(Path.Combine(metadata, "local_manager.json"), JsonSerializer.Serialize(new
        { sessionId = "manager", cliSessionId = cli, title = "fixture-display-title", cwd = claudeCwd, lastActivityAt = now }));
        File.WriteAllText(Path.Combine(runtime, "live.json"), JsonSerializer.Serialize(new { sessionId = cli, pid = 3, status = "busy" }));
        var use = new { type = "assistant", timestamp = now.AddSeconds(-3), cwd = claudeCwd, message = new
        { content = new[] { new { type = "tool_use", id = "tool-1", name = "Bash", input = new { command } } } } };
        using (var writer = new StreamWriter(transcript))
        {
            var image = "{\"image\":\"" + new string('A', 1100 * 1024) + "\"}";
            for (var i = 0; i < 39; i++) writer.WriteLine(image);
            writer.WriteLine(JsonSerializer.Serialize(use));
            for (var i = 0; i < 9; i++) writer.WriteLine(image);
        }
        var rollout = f.FilePath("codex.jsonl");
        File.WriteAllLines(rollout, new object[] {
            new { type = "session_meta", timestamp = now.AddMinutes(-1), payload = new { timestamp = now.AddSeconds(-1), cwd = root } },
            new { type = "event_msg", timestamp = now, payload = new { type = "task_started", turn_id = "turn" } },
            new { type = "turn_context", timestamp = now, payload = new { turn_id = "turn", model = "gpt-6.1-sol" } },
            new { type = "event_msg", timestamp = now, payload = new { type = "user_message", message = "新的任务卡。完整阅读并只执行 docs/job-5.md（含附件）" } }
        }.Select(r => JsonSerializer.Serialize(r)));
        var db = f.Database("codex.sqlite", "CREATE TABLE threads(id,title,cwd,model,source,rollout_path,recency_at_ms);" +
            "CREATE TABLE thread_spawn_edges(parent_thread_id,child_thread_id,status);" +
            $"INSERT INTO threads VALUES ('{thread}','fixture-worker-title','{root.Replace("'", "''")}','gpt-6.1-sol','exec','{rollout.Replace("'", "''")}',{now.ToUnixTimeMilliseconds()});");
        var missing = f.FilePath("missing");
        var fixturePaths = new WorkMonitorPaths(db, metadata, runtime, f.FilePath("projects"), missing, "");
        using var process = Process.GetCurrentProcess();
        var before = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var snapshot = new WorkMonitorCollector(fixturePaths, _ => true).Read();
        output.WriteLine($"fixture_bytes={new FileInfo(transcript).Length} elapsed_ms={watch.Elapsed.TotalMilliseconds:F2} process_cpu_ms={(process.TotalProcessorTime - before).TotalMilliseconds:F2}");
        Assert.True(new FileInfo(transcript).Length > 50 * 1024 * 1024);
        var groups = WorkDivision.Build(snapshot, now);
        Assert.Single(groups.Select(g => g.Key));
        var group = groups[0];
        Assert.Equal("Claude:manager", group.Key);
        var assignment = Assert.Single(group.Assignments);
        Assert.Equal(WorkLink.Inferred, assignment.Link);
        Assert.Equal(heading, assignment.What);
        Assert.Equal(heading, snapshot.Tasks.Single(t => t.Host == "Codex").TaskTitle);
        Assert.Equal("fixture-task", Assert.Single(snapshot.Tasks.Single(t => t.Host == "Claude").Dispatches).TaskId);
    }

    [Fact]
    public void DispatchCheckpointResumesAcrossRestartAndResetsForReplacementOrTruncation()
    {
        using var f = new ServiceFiles();
        var path = f.FilePath("trace.jsonl");
        var checkpoint = f.FilePath("checkpoint.json");
        string Entry(string call) => JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = Now, title = "PRIVATE-FIXTURE-TITLE",
            message = new { content = new[]
            { new { type = "tool_use", name = "Bash", id = call, input = new { command = "codex exec -m fixture-model PRIVATE-COMMAND" } } } }
        }) + "\n";
        var first = Entry("first");
        var second = Entry("second");
        File.WriteAllText(path, first + second[..^1]);
        var scanner = new DispatchScanner(checkpoint);
        Assert.Equal("first", Assert.Single(scanner.Read(path, default)).Call);
        scanner.Save();
        var saved = File.ReadAllText(checkpoint);
        Assert.DoesNotContain("PRIVATE-", saved);
        Assert.DoesNotContain("codex exec", saved);
        File.AppendAllText(path, "\n");
        scanner = new DispatchScanner(checkpoint);
        Assert.Equal(new[] { "first", "second" }, scanner.Read(path, default).Select(e => e.Call));
        Assert.Equal(second.Length, scanner.BytesRead);
        scanner.Save();
        var replacement = f.FilePath("replacement.jsonl");
        File.WriteAllText(replacement, Entry("third") + Entry("fourth"));
        Assert.Equal(new FileInfo(path).Length, new FileInfo(replacement).Length);
        File.Move(replacement, path, true);
        scanner = new DispatchScanner(checkpoint);
        Assert.Equal(new[] { "third", "fourth" }, scanner.Read(path, default).Select(e => e.Call));
        File.WriteAllText(path, Entry("last"));
        Assert.Equal("last", Assert.Single(scanner.Read(path, default)).Call);
    }

    [Fact]
    public void DormantOrProgressOnlyCollectionDoesNotScanDispatches()
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D");
        var project = Directory.CreateDirectory(f.FilePath("projects/P")).FullName;
        var path = Path.Combine(project, cli + ".jsonl");
        var command = "codex exec resume " + Guid.NewGuid().ToString("D");
        var tool = new { type = "tool_use", name = "Bash", id = "test", input = new { command } };
        var first = new { type = "user", uuid = "turn", message = new { content = "fixture" } };
        var second = new { type = "assistant", timestamp = Now, message = new { content = new[] { tool } } };
        File.WriteAllLines(path, new[] { JsonSerializer.Serialize(first), JsonSerializer.Serialize(second) });
        var metadata = f.Json("local_fixture.json", new { sessionId = "manager", cliSessionId = cli, lastActivityAt = Now.AddHours(-2) });
        File.SetLastWriteTimeUtc(path, Now.AddHours(-2).UtcDateTime);
        var missing = f.FilePath("missing");
        var collector = new WorkMonitorCollector(new(missing, f.Root, missing, f.FilePath("projects"), missing, missing));
        Assert.Empty(Assert.Single(collector.Read().Tasks).Dispatches);
        Assert.Equal(0, collector.DispatchBytesRead);
        var metadataWrite = File.GetLastWriteTimeUtc(metadata);
        File.WriteAllText(metadata, JsonSerializer.Serialize(new { sessionId = "manager", cliSessionId = cli, lastActivityAt = Now }));
        File.SetLastWriteTimeUtc(metadata, metadataWrite.AddSeconds(2));
        Assert.Empty(Assert.Single(collector.Read(details: false).Tasks).Dispatches);
        Assert.Equal(0, collector.DispatchBytesRead);
        Assert.Single(Assert.Single(collector.Read().Tasks).Dispatches);
        Assert.True(collector.DispatchBytesRead > 0);
    }
}
