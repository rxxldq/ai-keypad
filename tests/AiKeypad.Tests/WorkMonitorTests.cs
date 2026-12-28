using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

public sealed class WorkMonitorTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static string Lines(ServiceFiles f, string name, params object[] records)
    {
        var path = f.FilePath(name);
        File.WriteAllText(path, string.Join("\n", records.Select(r => JsonSerializer.Serialize(r))) + "\n"); return path;
    }
    private static object Event(string kind, string turn, string? time = null) => new { type = "event_msg", timestamp = time ?? DateTimeOffset.UtcNow.ToString("O"), payload = new { type = kind, turn_id = turn } };
    private static object Context(string turn, string model) => new { type = "turn_context", payload = new { turn_id = turn, model, effort = "high" } };
    private static object Call(string name, string call, object args) => new { type = "response_item", payload = new { type = "function_call", name, call_id = call, arguments = JsonSerializer.Serialize(args) } };
    private static object Output(string call, string child) => new { type = "response_item", payload = new { type = "function_call_output", call_id = call, output = JsonSerializer.Serialize(new { agent_id = child }) } };
    private static object User(string uuid) => new { type = "user", uuid, message = new { role = "user", content = "PRIVATE_CONVERSATION_MUST_NOT_BE_RETAINED" } };
    private static object Assistant(string model, params object[] content) => new { type = "assistant", timestamp = DateTimeOffset.UtcNow.ToString("O"), message = new { model, content } };
    private static object ClaudePlan(string status, string content = "核对 schema") => new { type = "tool_use", id = "plan-call", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content, status } }, scope = "turn" } };
    private static string Sql(string s) => s.Replace("'", "''");
    private static WorkMonitorPaths Paths(ServiceFiles f, string? codex = null, string? nim = null) => new(codex ?? f.FilePath("missing-codex.sqlite"), f.FilePath("metadata"), f.FilePath("runtime"), f.FilePath("projects"), nim ?? f.FilePath("missing-nim.sqlite"), f.FilePath("routes.jsonl"));
    private static string CodexDb(ServiceFiles f, string rows, string edges = "") => f.Database("codex.sqlite", "CREATE TABLE threads(id TEXT,title TEXT,name TEXT,cwd TEXT,model TEXT,reasoning_effort TEXT,source TEXT,rollout_path TEXT,recency_at_ms INTEGER); CREATE TABLE thread_spawn_edges(parent_thread_id TEXT,child_thread_id TEXT,status TEXT);" + rows + edges);

    [Fact]
    public void CodexPlanBelongsToTurnAndHalfLineDoesNotDiscardCompletePredecessor()
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "rollout.jsonl", Event("task_started", "old"), Context("old", "old-model"),
            Call("update_plan", "p1", new { plan = new[] { new { step = "旧 Plan", status = "completed" } } }), Event("task_complete", "old"),
            Event("task_started", "new"), Context("new", "gpt-6.2-sol"),
            Call("functions.update_plan", "p2", new { plan = new[] { new { step = "当前任务", status = "in_progress" } } }));
        File.AppendAllText(log, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"");
        var trace = WorkMonitorParsing.Codex(log, DateTimeOffset.UtcNow);
        Assert.Equal("new", trace.Turn); Assert.Equal(WorkStatus.Running, trace.Status); Assert.Equal("gpt-6.2-sol", trace.Model);
        Assert.Equal("当前任务", Assert.Single(trace.Plan).Content); Assert.Equal("in_progress", trace.Plan[0].Status);
        // A new turn with no Plan must not inherit the previous turn's Plan or model.
        Lines(f, "new.jsonl", Event("task_started", "old"), Call("update_plan", "p", new { plan = new[] { new { step = "old", status = "pending" } } }), Event("task_started", "different"));
        var next = WorkMonitorParsing.Codex(f.FilePath("new.jsonl"), DateTimeOffset.UtcNow);
        Assert.Empty(next.Plan); Assert.Empty(next.Model);
    }

    [Fact]
    public void SameNamedCodexChildrenUseOnlyPairedCallsAndExactEdgesIncludingExec()
    {
        using var f = new ServiceFiles();
        var parent1 = Lines(f, "p1.jsonl", Event("task_started", "t1"),
            Call("spawn_agent", "a", new { task_name = "已配对任务", message = "检查 A" }), Output("a", "c1"),
            Call("spawn_agent", "unpaired", new { task_name = "禁止猜测", message = "检查 B" }));
        var parent2 = Lines(f, "p2.jsonl", Event("task_started", "t2"), Call("spawn_agent", "b", new { task_name = "别的父任务", message = "检查 C" }), Output("b", "c2"));
        var child = Lines(f, "child.jsonl", Event("task_complete", "ended"), Context("ended", "actual-child"));
        var db = CodexDb(f, $"INSERT INTO threads VALUES('p1','同名','manager','P','configured','high','cli','{Sql(parent1)}',3),('p2','同名','manager','P','configured','high','cli','{Sql(parent2)}',2),('c1','同名','worker','P','configured','high','exec','{Sql(child)}',1),('c2','同名','worker','P','configured','high','subagent','{Sql(child)}',1),('c3','安全原标题','worker','P','configured','high','subagent','{Sql(child)}',1);",
            "INSERT INTO thread_spawn_edges VALUES('p1','c1','open'),('p2','c2','open'),('p1','c3','open');");
        var s = new WorkMonitorCollector(Paths(f, db) with { Routing = "" }).Read();
        Assert.Equal(5, s.Tasks.Count);
        var c1 = s.Tasks.Single(t => t.Id == "c1"); Assert.Equal("p1", c1.ParentId); Assert.Equal("已配对任务", c1.Title); Assert.Equal(WorkStatus.Ended, c1.Status);
        Assert.Contains("actual-child", c1.Model);
        Assert.Equal("别的父任务", s.Tasks.Single(t => t.Id == "c2").Title);
        Assert.Equal("安全原标题", s.Tasks.Single(t => t.Id == "c3").Title);
    }

    [Fact]
    public void RoutesRemainIndependentReadyAndHoldAreNeverTaskExecution()
    {
        using var f = new ServiceFiles();
        object Route(string task, string phase, bool allowed, string time) => new { projectRoot = "P", taskId = task, phaseId = phase, kind = "implementation", time, decision = new { dispatchAllowed = allowed, executor = "codex", model = "gpt-6.2-sol", reasoningEffort = "high" } };
        var path = Lines(f, "routes.jsonl", Route("same", "one", false, "2026-12-12T01:00:00Z"), Route("same", "one", true, "2026-12-12T02:00:00Z"), Route("same", "two", false, "2026-12-12T03:00:00Z"));
        File.AppendAllText(path, "{partial");
        var snapshot = new WorkMonitorCollector(Paths(f)).Read();
        Assert.Empty(snapshot.Tasks); Assert.Equal(2, snapshot.Routes.Count);
        Assert.Equal("READY", snapshot.Routes.Single(r => r.Phase == "one").State);
        Assert.Equal("路由就绪，派发未证实", snapshot.Routes.Single(r => r.Phase == "one").Evidence);
        Assert.Equal("HOLD", snapshot.Routes.Single(r => r.Phase == "two").State);
        Assert.Equal("暂停/未派发", snapshot.Routes.Single(r => r.Phase == "two").Evidence);
    }

    [Fact]
    public void ClaudeActualModelAndStructuredPlansUseUserBoundaryNotToolResult()
    {
        using var f = new ServiceFiles();
        var p = Lines(f, "claude.jsonl", User("turn-1"), Assistant("claude-opus-4-6", ClaudePlan("in_progress")),
            new { type = "user", uuid = "tool-result", message = new { content = new[] { new { type = "tool_result", tool_use_id = "plan-call" } } } },
            Assistant("claude-opus-4-6", ClaudePlan("completed")));
        var trace = WorkMonitorParsing.Claude(p);
        Assert.Equal("turn-1", trace.Turn); Assert.Equal("claude-opus-4-6", trace.Model); Assert.Equal("completed", Assert.Single(trace.Plan).Status);
        File.AppendAllText(p, JsonSerializer.Serialize(User("turn-2")) + "\n");
        trace = WorkMonitorParsing.Claude(p); Assert.Equal("turn-2", trace.Turn); Assert.Empty(trace.Plan); Assert.Equal("claude-opus-4-6", trace.Model); // finished plan cleared, model kept for the same session
        var projected = WorkMonitorParsing.ClaudeProjection(JsonSerializer.SerializeToElement(User("private")))!.Value.ToString();
        Assert.DoesNotContain("PRIVATE_CONVERSATION", projected);
    }

    [Fact]
    public void ClaudeFixtureCollectsLiveRuntimeAndDoesNotLetCorruptMetadataHideValidSession()
    {
        using var f = new ServiceFiles(); var paths = Paths(f); var cli = Guid.NewGuid().ToString();
        Directory.CreateDirectory(paths.ClaudeMetadata); Directory.CreateDirectory(paths.ClaudeRuntime);
        var project = Path.Combine(paths.ClaudeProjects, "project"); Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(paths.ClaudeMetadata, "local_valid.json"), JsonSerializer.Serialize(new { sessionId = "local_" + cli, cliSessionId = cli, title = "实际任务", cwd = "P", model = "configured-alias", lastActivityAt = DateTimeOffset.UtcNow.ToString("O") }));
        File.WriteAllText(Path.Combine(paths.ClaudeMetadata, "local_broken.json"), "{broken");
        File.WriteAllText(Path.Combine(paths.ClaudeRuntime, "live.json"), JsonSerializer.Serialize(new { sessionId = cli, pid = 123, status = "busy" }));
        var transcript = Lines(f, "temp.jsonl", User("u1"), Assistant("actual-opus", ClaudePlan("pending"), new { type = "tool_use", id = "agent-call", name = "Agent", input = new { description = "检查代码", model = "opus" } }));
        File.Copy(transcript, Path.Combine(project, cli + ".jsonl"));
        var snapshot = new WorkMonitorCollector(paths, _ => true).Read();
        var parent = snapshot.Tasks.Single(t => t.Title == "实际任务");
        Assert.Equal(WorkStatus.Running, parent.Status); Assert.Contains("actual-opus", parent.Model); Assert.Single(parent.Plan);
        var child = snapshot.Tasks.Single(t => t.ParentId == parent.Id); Assert.Equal(WorkStatus.UnverifiedCall, child.Status); Assert.Contains("实际未知", child.Model);
        Assert.Contains(snapshot.Notices, n => n.Contains("元数据损坏"));
    }

    [Fact]
    public void NimParentCreatorAndStatesAreEvidenceAndModelsStayConfigured()
    {
        using var f = new ServiceFiles();
        var db = f.Database("nim.sqlite", "CREATE TABLE ai_sessions(id TEXT,title TEXT,provider TEXT,model TEXT,agent_role TEXT,created_by_session_id TEXT,parent_session_id TEXT,provider_session_id TEXT,status TEXT,last_activity TEXT,workspace_id TEXT,is_archived INTEGER); INSERT INTO ai_sessions VALUES('parent','同名','claude','opus','manager',NULL,NULL,NULL,'running','2026-12-13T00:00:00Z','W',0),('child','同名','codex','6.2 Sol','worker','parent','parent','absent','waiting_for_input','2026-12-13T00:00:01Z','W',0),('idle','同名','codex','6.2 Sol','reviewer','parent',NULL,NULL,'idle','2026-12-13T00:00:02Z','W',0);");
        var snapshot = new WorkMonitorCollector(Paths(f, nim: db)).Read();
        Assert.Equal(3, snapshot.Tasks.Count);
        Assert.Equal(WorkStatus.Running, snapshot.Tasks.Single(t => t.Id == "parent").Status);
        var child = snapshot.Tasks.Single(t => t.Id == "child"); Assert.Equal("parent", child.ParentId); Assert.Equal(WorkStatus.Pending, child.Status); Assert.Contains("配置", child.Model); Assert.Empty(child.Plan);
        var idle = snapshot.Tasks.Single(t => t.Id == "idle"); Assert.Empty(idle.ParentId); Assert.Contains("created_by_session_id=parent", idle.Evidence); Assert.Equal(WorkStatus.Idle, idle.Status);
    }

    [Fact]
    public void OldStartOrScanLimitDoesNotClaimCurrentRunningAndMismatchedEndIsIgnored()
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "old.jsonl", Event("task_started", "a", "2020-01-01T00:00:00Z"), Context("a", "actual"), Event("task_complete", "unrelated"));
        var trace = WorkMonitorParsing.Codex(log, DateTimeOffset.UtcNow);
        Assert.Equal(WorkStatus.StaleRunning, trace.Status); Assert.Equal("a", trace.Turn);
        File.WriteAllText(log, new string('x', WorkMonitorJson.MaxBytes) + "\n" + JsonSerializer.Serialize(Event("task_started", "b")) + "\n");
        trace = WorkMonitorParsing.Codex(log, DateTimeOffset.UtcNow); Assert.True(trace.Limited); Assert.Equal(WorkStatus.Running, trace.Status);
    }

    [Fact]
    public async Task VisibleServicePerformsBackgroundAndManualRefreshAndStopsOnHide()
    {
        using var f = new ServiceFiles(); var paths = Paths(f);
        await using var service = new WorkMonitorService(paths, TimeSpan.FromMinutes(1), changeDelay: TimeSpan.FromMilliseconds(25));
        var count = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += _ => { if (Interlocked.Increment(ref count) == 1) first.TrySetResult(); else second.TrySetResult(); };
        service.SetVisible(true); await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
        File.WriteAllText(paths.Routing, "{\"taskId\":\"changed\"}\n");
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(service.IsPolling); service.SetVisible(false); Assert.False(service.IsPolling);
        await service.DisposeAsync(); var stopped = count; await Task.Delay(90); Assert.Equal(stopped, count);
        await using var manual = new WorkMonitorService(Paths(f)); var snapshot = await manual.RefreshAsync();
        Assert.False(manual.IsPolling); Assert.NotEmpty(snapshot.Notices);
    }

    [Fact]
    public void ScanLineLimitAndMissingColumnsDegradeWithoutSwallowingOtherRecords()
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "lines.jsonl", Event("task_started", "too-old"));
        File.AppendAllText(log, string.Concat(Enumerable.Repeat("{\"type\":\"ignored\"}\n", WorkMonitorJson.MaxLines)));
        var trace = WorkMonitorParsing.Codex(log, DateTimeOffset.UtcNow);
        Assert.True(trace.Limited); Assert.Equal(WorkStatus.Unknown, trace.Status); Assert.Empty(trace.Turn);
        var db = f.Database("minimal.sqlite", "CREATE TABLE threads(id TEXT,title TEXT,recency_at_ms INTEGER); INSERT INTO threads VALUES('minimal','保留任务',1);");
        var snapshot = new WorkMonitorCollector(Paths(f, codex: db)).Read();
        Assert.Equal("保留任务", Assert.Single(snapshot.Tasks).Title);
        Assert.Contains(snapshot.Notices, n => n.Contains("缺列")); Assert.Contains(snapshot.Notices, n => n.Contains("父子边不可用"));
        Lines(f, "damaged.jsonl", Event("task_started", "a"));
        File.AppendAllText(f.FilePath("damaged.jsonl"), "{bad}\n" + JsonSerializer.Serialize(Context("a", "actual")) + "\n{half");
        trace = WorkMonitorParsing.Codex(f.FilePath("damaged.jsonl"), DateTimeOffset.UtcNow);
        Assert.Equal(1, trace.Damaged); Assert.Equal("actual", trace.Model);
    }

    [Fact]
    public void NimReusesPlanOnlyOnExactProviderIdAndKeepsHostsDistinct()
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "provider.jsonl", Event("task_started", "t"), Context("t", "actual-sol"),
            Call("update_plan", "p", new { plan = new[] { new { step = "检查精确关系", status = "in_progress" } } }));
        var codex = CodexDb(f, $"INSERT INTO threads VALUES('provider-id','同名','Sol','P','config','high','exec','{Sql(log)}',1);");
        var nim = f.Database("linked.sqlite", "CREATE TABLE ai_sessions(id TEXT,title TEXT,provider TEXT,model TEXT,agent_role TEXT,created_by_session_id TEXT,parent_session_id TEXT,provider_session_id TEXT,status TEXT,last_activity TEXT,workspace_id TEXT,is_archived INTEGER); INSERT INTO ai_sessions VALUES('exact','同名','openai-codex','config','worker',NULL,NULL,'provider-id','running','2026-12-13T00:00:00Z','W',0),('different','同名','claude-code','config','worker',NULL,NULL,'provider-id','running','2026-12-13T00:00:00Z','W',0);");
        var snapshot = new WorkMonitorCollector(Paths(f, codex, nim)).Read();
        var exact = snapshot.Tasks.Single(t => t.Id == "exact"); Assert.Single(exact.Plan); Assert.Contains("actual-sol", exact.Model);
        var different = snapshot.Tasks.Single(t => t.Id == "different"); Assert.Empty(different.Plan); Assert.Contains("配置", different.Model);
        Assert.Equal(3, snapshot.Tasks.Count);
    }

    [Fact]
    public void ClaudeChildUsesExactStructuredAgentIdAndActualTranscriptModel()
    {
        using var f = new ServiceFiles(); var paths = Paths(f); var cli = Guid.NewGuid().ToString();
        Directory.CreateDirectory(paths.ClaudeMetadata); Directory.CreateDirectory(paths.ClaudeRuntime);
        var project = Path.Combine(paths.ClaudeProjects, "P"); Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(paths.ClaudeMetadata, "local_session.json"), JsonSerializer.Serialize(new { sessionId = "host-parent", cliSessionId = cli, title = "父任务" }));
        var parent = Lines(f, "parent.jsonl", User("parent-turn"), Assistant("actual-parent", new { type = "tool_use", id = "dispatch-1", name = "Agent", input = new { description = "精确子任务", model = "opus", name = "review" } }),
            new { type = "user", uuid = "result", toolUseResult = new { agentId = "abc123", status = "completed", resolvedModel = "fallback-model" }, message = new { content = new[] { new { type = "tool_result", tool_use_id = "dispatch-1", is_error = false } } } });
        File.Copy(parent, Path.Combine(project, cli + ".jsonl"));
        var subdir = Path.Combine(project, cli, "subagents"); Directory.CreateDirectory(subdir);
        var child = Lines(f, "agent.jsonl", User("child-turn"), Assistant("actual-child-opus", ClaudePlan("completed", "子任务 Plan")));
        File.Copy(child, Path.Combine(subdir, "agent-abc123.jsonl"));
        var snapshot = new WorkMonitorCollector(paths).Read();
        var task = snapshot.Tasks.Single(t => t.ParentId == "host-parent");
        Assert.Equal("abc123", task.Id); Assert.Contains("actual-child-opus", task.Model); Assert.Contains("调用别名=opus", task.Model);
        Assert.Equal(WorkStatus.EndedAgent, task.Status); Assert.Equal("子任务 Plan", Assert.Single(task.Plan).Content);
        Assert.Equal("child-turn", task.Turn); Assert.Equal("actual-child-opus", task.ModelId); Assert.True(task.ModelObserved);
        Assert.Empty(snapshot.Tasks.Single(t => t.Id == "host-parent").Plan);
    }

    [Fact]
    public void WindowKeepsSelectionOnRefreshAndStopsPollingWhenHiddenOrClosed()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                WorkMonitorWindow? window = null;
                try
                {
                    using var f = new ServiceFiles(); var paths = Paths(f);
                    var log = Lines(f, "ui.jsonl", Event("task_started", "ui-turn"), Context("ui-turn", "actual"));
                    var db = CodexDb(f, $"INSERT INTO threads VALUES('selected','任务','Sol','P','config','high','exec','{Sql(log)}',1);");
                    // Nothing has been read yet: the window must not show before it has the task to draw.
                    await using (var cold = new WorkMonitorService(paths with { CodexDatabase = db }, TimeSpan.FromHours(1)))
                    {
                        var opening = window = new WorkMonitorWindow(cold); var drawn = -1;
                        opening.IsVisibleChanged += (_, _) => { if (opening.IsVisible) drawn = opening.TaskCount; };
                        opening.Present("Codex:selected"); Assert.True(opening.IsOpen); Assert.False(opening.IsVisible);
                        for (var i = 0; i < 100 && !opening.IsVisible; i++) await Task.Delay(30);
                        Assert.Equal(1, drawn); opening.Close(); window = null;
                    }
                    await using var service = new WorkMonitorService(paths with { CodexDatabase = db }, TimeSpan.FromHours(1));
                    window = new WorkMonitorWindow(service); window.Show();
                    await service.RefreshAsync(); await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    window.SelectedKey = "Codex:selected";
                    await service.RefreshAsync(); await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.Equal("Codex:selected", window.SelectedKey);
                    window.Hide(); Assert.False(service.IsPolling);
                    window.Show(); Assert.True(service.IsPolling);
                    // It leaves empty, so its last picture cannot flash when it comes back; opening again while it leaves keeps it.
                    window.Dismiss(); Assert.False(window.IsOpen); Assert.Equal(0, window.Opacity);
                    window.Present(); Assert.True(window.IsOpen);
                    await Task.Delay(400); Assert.True(window.IsVisible); Assert.Equal(1, window.Opacity);
                    window.Dismiss(); await Task.Delay(150); Assert.False(window.IsVisible); Assert.False(service.IsPolling);
                    // An abandoned opening must not show the window for the next one.
                    window.Present(); window.Dismiss(); window.Present(); await Task.Delay(400); Assert.True(window.IsVisible); Assert.Equal(1, window.Opacity);
                    window.Dismiss(); await Task.Delay(150);
                    // Closed again before the read is done: it never shows and nothing keeps reading.
                    window.Present(); window.Dismiss(); await Task.Delay(400); Assert.False(window.IsVisible); Assert.False(window.IsOpen); Assert.False(service.IsPolling);
                    window.Present(); await Task.Delay(400); Assert.True(window.IsVisible); Assert.True(service.IsPolling);
                    window.Dismiss(); await Task.Delay(150); window.Present();
                    window.Close(); Assert.False(service.IsPolling); window = null;
                    await service.DisposeAsync();
                }
                catch (Exception e) { failure = e; }
                finally { window?.Close(); dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
            });
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string NimSchema => "CREATE TABLE ai_sessions(id TEXT,title TEXT,provider TEXT,model TEXT,agent_role TEXT,created_by_session_id TEXT,parent_session_id TEXT,provider_session_id TEXT,status TEXT,last_activity TEXT,workspace_id TEXT,is_archived INTEGER);";
    [Fact]
    public void ProductionClaudeCliProviderUsesTranscriptWithoutDesktopAndRuntimeOnlyIsNotDuplicated()
    {
        using var f = new ServiceFiles(); var paths = Paths(f); var desktop = Guid.NewGuid().ToString(); var live = Guid.NewGuid().ToString(); var nimOnly = Guid.NewGuid().ToString();
        Directory.CreateDirectory(paths.ClaudeMetadata); Directory.CreateDirectory(paths.ClaudeRuntime);
        var project = Path.Combine(paths.ClaudeProjects, "P"); Directory.CreateDirectory(project);
        foreach (var cli in new[] { desktop, live, nimOnly })
        {
            var assistant = JsonSerializer.SerializeToElement(Assistant("claude-opus-5-5", ClaudePlan("in_progress")));
            var withCwd = assistant.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()); withCwd["cwd"] = JsonSerializer.SerializeToElement(@"C:\Example\Projects\RealProject");
            var file = Lines(f, cli + ".jsonl", User("turn-" + cli), withCwd);
            File.Copy(file, Path.Combine(project, cli + ".jsonl"));
        }
        File.WriteAllText(Path.Combine(paths.ClaudeMetadata, "local_desktop.json"), JsonSerializer.Serialize(new { sessionId = "desktop-id", cliSessionId = desktop, title = "桌面任务" }));
        foreach (var cli in new[] { desktop, live })
            File.WriteAllText(Path.Combine(paths.ClaudeRuntime, cli + ".json"), JsonSerializer.Serialize(new { sessionId = cli, name = "CLI 任务", cwd = @"C:\Example\P", pid = 123, status = "busy" }));
        var nim = f.Database("production.sqlite", NimSchema + $"INSERT INTO ai_sessions VALUES('nim-live','任务','claude-code','alias','manager',NULL,NULL,'{live}','idle','2026-12-13T00:00:00Z','W',0),('nim-only','任务','claude-code','alias','worker',NULL,NULL,'{nimOnly}','running','2026-12-13T00:00:00Z','W',0);");
        var collector = new WorkMonitorCollector(paths with { NimDatabase = nim }, _ => true); var snapshot = collector.Read();
        Assert.Equal(2, snapshot.Tasks.Count(t => t.Host == "Claude"));
        Assert.Single(snapshot.Tasks, t => t.ProviderSessionId == desktop);
        Assert.Equal(WorkStatus.Running, snapshot.Tasks.Single(t => t.Id == live).Status);
        Assert.Equal(WorkStatus.Idle, snapshot.Tasks.Single(t => t.Id == "nim-live").Status);
        var only = snapshot.Tasks.Single(t => t.Id == "nim-only"); Assert.Equal(WorkStatus.Running, only.Status); Assert.Single(only.Plan); Assert.Equal("turn-" + nimOnly, only.Turn);
        Assert.Equal("claude-opus-5-5", only.ModelId); Assert.True(only.ModelObserved);
        Assert.Equal(@"C:\Example\Projects\RealProject", only.ProjectPath);
        Assert.Equal(3, collector.TraceReads); collector.Read(); Assert.Equal(3, collector.TraceReads);
        File.AppendAllText(Path.Combine(project, nimOnly + ".jsonl"), JsonSerializer.Serialize(User("next-turn")) + "\n");
        var next = collector.Read().Tasks.Single(t => t.Id == "nim-only");
        // "继续" starts a new turn on the same plan: the plan, model and directory are kept (a new item list would replace the plan).
        Assert.Equal("next-turn", next.Turn); Assert.Single(next.Plan); Assert.Equal(@"C:\Example\Projects\RealProject", next.ProjectPath); Assert.True(next.ModelObserved);
    }

    [Theory]
    [InlineData("completed", WorkStatus.EndedAgent)]
    [InlineData("failed", WorkStatus.ErrorAgent)]
    [InlineData("async_launched", WorkStatus.Running)]
    [InlineData("", WorkStatus.UnverifiedAgent)]
    public void AgentResultKeepsExactStatusAndResolvedModelWithoutInventingCompletion(string status, string expected)
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "agent-result.jsonl", User("turn"), Assistant("parent", new { type = "tool_use", id = "call", name = "Agent", input = new { description = "检查", model = "opus", subagent_type = "reviewer" } }),
            new { type = "user", uuid = "result", timestamp = DateTimeOffset.UtcNow.ToString("O"), toolUseResult = new { status, resolvedModel = "claude-opus-5-5", agentId = "agent-id", isAsync = false }, message = new { content = new[] { new { type = "tool_result", tool_use_id = "call" } } } });
        var spawn = Assert.Single(WorkMonitorParsing.Claude(log).Spawns);
        Assert.Equal(expected, spawn.State); Assert.Equal("claude-opus-5-5", spawn.ResolvedModel); Assert.Equal("agent-id", spawn.Child); Assert.Equal("reviewer", spawn.Role);
        Assert.Equal(status is "completed" or "failed", spawn.EndedAt is not null);
    }

    [Fact]
    public void BatchedToolResultsCannotApplyOneAgentsResultToAnotherCall()
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "batch.jsonl", User("turn"), Assistant("p", new { type = "tool_use", id = "a", name = "Agent", input = new { description = "a" } }, new { type = "tool_use", id = "b", name = "Agent", input = new { description = "b" } }),
            new { type = "user", uuid = "result", toolUseResult = new { status = "completed", agentId = "one-agent" }, message = new { content = new[] { new { type = "tool_result", tool_use_id = "a" }, new { type = "tool_result", tool_use_id = "b" } } } });
        Assert.All(WorkMonitorParsing.Claude(log).Spawns, s => { Assert.Empty(s.Child); Assert.Equal(WorkStatus.UnverifiedCall, s.State); });
    }

    [Fact]
    public void LargeCodexPrefixDoesNotOverrideObservedCurrentStartAndExecTitleIsOneLine()
    {
        using var f = new ServiceFiles(); var log = f.FilePath("large.jsonl");
        File.WriteAllText(log, new string('x', WorkMonitorJson.MaxBytes) + "\n" + JsonSerializer.Serialize(Event("task_started", "now")) + "\n" + JsonSerializer.Serialize(Context("now", "gpt-6.2-sol")) + "\n");
        var trace = WorkMonitorParsing.Codex(log, DateTimeOffset.UtcNow); Assert.True(trace.Limited); Assert.Equal(WorkStatus.Running, trace.Status); Assert.NotNull(trace.StartedAt);
        var db = CodexDb(f, $"INSERT INTO threads VALUES('exec','\n# 实现采集\n后面是正文不要渲染','Sol','P','config','high','exec','{Sql(log)}',1);");
        var snapshot = new WorkMonitorCollector(Paths(f, db)).Read(); var task = Assert.Single(snapshot.Tasks);
        Assert.Equal("实现采集", task.Title); Assert.Equal("exec", task.Source); Assert.NotNull(task.StartedAt);
        Assert.Single(WorkMonitorView.Select(snapshot.Tasks, 0, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void RecentToolMetadataKeepsLongCodexTaskActiveWithoutInspectingArguments()
    {
        using var f = new ServiceFiles();
        var log = Lines(f, "active-tools.jsonl", Event("task_started", "current", "2020-01-01T00:00:00Z"),
            new { type = "response_item", timestamp = DateTimeOffset.UtcNow.ToString("O"), payload = new { type = "function_call", name = "exec_command", call_id = "shell", arguments = "PRIVATE_TOOL_BODY_IS_NOT_JSON" } });
        var trace = WorkMonitorParsing.Codex(log, DateTimeOffset.UtcNow);
        Assert.Equal(WorkStatus.Running, trace.Status); Assert.Equal(0, trace.Damaged); Assert.Empty(trace.Plan);
    }

    [Fact]
    public void FixtureColdAndHotReadsReuseUnchangedFilesAndInvalidateChangedFile()
    {
        using var f = new ServiceFiles(); var rows = new System.Text.StringBuilder();
        for (var i = 0; i < 20; i++)
        {
            var log = f.FilePath("perf-" + i + ".jsonl");
            File.WriteAllText(log, string.Concat(Enumerable.Repeat("{\"type\":\"ignored\",\"padding\":\"" + new string('x', 300) + "\"}\n", 2500)) + JsonSerializer.Serialize(Event("task_started", "perf")) + "\n" + JsonSerializer.Serialize(Context("perf", "gpt-6.2-sol")) + "\n");
            rows.Append($"INSERT INTO threads VALUES('p{i}','fixture','Sol','P','config','high','exec','{Sql(log)}',{i});");
        }
        var db = CodexDb(f, rows.ToString()); var collector = new WorkMonitorCollector(Paths(f, db));
        var watch = System.Diagnostics.Stopwatch.StartNew(); var cold = collector.Read(); var coldMs = watch.Elapsed.TotalMilliseconds;
        var parses = collector.TraceReads; watch.Restart(); var hot = collector.Read(); var hotMs = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(20, parses); Assert.Equal(parses, collector.TraceReads); Assert.Equal(cold.Tasks.Count, hot.Tasks.Count);
        output.WriteLine($"fixture_files=20; cold_ms={coldMs:F3}; hot_ms={hotMs:F3}; hot_trace_reparses={collector.TraceReads - parses}");
        File.AppendAllText(f.FilePath("perf-0.jsonl"), JsonSerializer.Serialize(Event("task_complete", "perf")) + "\n");
        Assert.Equal(WorkStatus.Ended, collector.Read().Tasks.Single(t => t.Id == "p0").Status); Assert.Equal(parses + 1, collector.TraceReads);
    }

    private static readonly DateTimeOffset DivisionNow = DateTimeOffset.Parse("2026-12-13T10:00:00Z");
    private static WorkMonitorTask DivisionTask(string id, string parent = "", string source = "cli", string host = "Codex", string status = WorkStatus.Running, string project = @"C:\Example\P", string model = "gpt-6.2-sol", int startMinutes = -20) =>
        new(host + ":" + id, host, id, "# 实现监视器\n后面原文", project, parent, "executor", model, status, "fixture", "turn-" + id, DivisionNow.AddMinutes(-1), [])
        { ModelId = model, ModelObserved = true, Source = source, Effort = "high", StartedAt = DivisionNow.AddMinutes(startMinutes), ProjectPath = project };
    private static WorkMonitorRoute DivisionRoute(string id = "route", int minutes = -6, string project = @"C:\Example\P", string model = "gpt-6.2-sol", string state = "READY") =>
        new(id, project, "# 复核实现\n细节", "phase", "code-review", "codex", model, "high", state, "fixture", DivisionNow.AddMinutes(minutes));
    private static WorkMonitorSnapshot DivisionSnapshot(WorkMonitorTask[] tasks, params WorkMonitorRoute[] routes) => new(tasks, routes, [], DivisionNow);

    [Fact]
    public void DivisionUsesConfirmedParentsReadableNamesPlanCountsAndModelNames()
    {
        var parent = DivisionTask("p", host: "Claude", model: "claude-opus-5-5", project: @"\\?\C:\Example\Projects\Monitor") with { Plan = [new("检查", "completed"), new("实现", "in_progress"), new("复核", "pending")] };
        var child = DivisionTask("c", parent: "p", host: "Claude") with { TaskTitle = "# 子任务\n正文", Role = "reviewer" };
        var group = Assert.Single(WorkDivision.Build(DivisionSnapshot([parent, child]), DivisionNow));
        Assert.Equal("实现监视器", group.Title); Assert.Equal("Monitor", group.Project); Assert.Equal(@"C:\Example\Projects\Monitor", group.ProjectPath);
        Assert.Equal("Opus 5.5", group.Manager.DisplayName); Assert.True(group.Manager.Observed); Assert.Equal(1, group.PlanDone); Assert.Equal(3, group.PlanTotal);
        Assert.Equal(new[] { WorkStatus.Done, WorkStatus.Doing, WorkStatus.Todo }, group.PlanSteps.Select(s => s.Status));
        var assignment = Assert.Single(group.Assignments); Assert.Equal(WorkLink.Confirmed, assignment.Link); Assert.Equal(WorkStatus.RoleReview, assignment.Role); Assert.Equal("子任务", assignment.What); Assert.Equal("实现监视器", assignment.ParentName); Assert.Equal("high", assignment.Who.Effort);
    }

    [Fact]
    public void DivisionExecInferenceRequiresUniqueProjectWindowAndReadyModelEvidence()
    {
        var manager = DivisionTask("p", host: "Claude", model: "claude-opus-5-5"); var exec = DivisionTask("exec", source: "exec", startMinutes: -5);
        var snapshot = DivisionSnapshot([manager, exec], DivisionRoute());
        var group = Assert.Single(WorkDivision.Build(snapshot, DivisionNow)); Assert.Equal(WorkLink.Inferred, Assert.Single(group.Assignments).Link);
        Assert.Equal(3, WorkDivision.Build(snapshot with { Tasks = [manager, DivisionTask("other"), exec] }, DivisionNow).Length);
        Assert.Equal(2, WorkDivision.Build(snapshot with { Routes = [] }, DivisionNow).Length);
        var mismatched = WorkDivision.Build(snapshot with { Routes = [DivisionRoute(model: "different-model")] }, DivisionNow);
        Assert.Equal(2, mismatched.Length); Assert.DoesNotContain(mismatched.SelectMany(g => g.Assignments), a => a.Link == WorkLink.Inferred);
        Assert.Equal(3, WorkDivision.Build(snapshot with { Tasks = [manager, exec with { StartedAt = DivisionNow.AddMinutes(-30) }] }, DivisionNow).Length);
    }

    [Fact]
    public void DivisionClaudeCwdCanUseOnlyUniqueExplicitRouteManager()
    {
        var manager = DivisionTask("p", host: "Claude", project: @"C:\Example\Users\Person", model: "claude-opus-5-5");
        var exec = DivisionTask("exec", source: "exec", startMinutes: -5); var route = DivisionRoute() with { ManagerId = "p" };
        var group = Assert.Single(WorkDivision.Build(DivisionSnapshot([manager, exec], route), DivisionNow));
        Assert.Equal(@"C:\Example\P", group.ProjectPath); Assert.Equal(WorkLink.Inferred, Assert.Single(group.Assignments).Link);
        Assert.Equal(2, WorkDivision.Build(DivisionSnapshot([manager, exec], route with { ManagerId = "not-p" }), DivisionNow).Length);
    }

    [Fact]
    public void DivisionReadyNeverClaimsExecutionAndOldHoldAndFutureRecordsDisappear()
    {
        var groups = WorkDivision.Build(DivisionSnapshot([], DivisionRoute(), DivisionRoute("old", -11), DivisionRoute("hold", state: "HOLD"), DivisionRoute("future", 1)), DivisionNow);
        var group = Assert.Single(groups); var assignment = Assert.Single(group.Assignments);
        Assert.Equal(WorkStatus.Unconfirmed, assignment.Status); Assert.Equal(WorkLink.Unconfirmed, assignment.Link); Assert.False(assignment.Who.Observed); Assert.Null(assignment.StartedAt);
        Assert.Equal(WorkStatus.Unconfirmed, group.Status); Assert.Null(group.StartedAt);
    }

    [Fact]
    public void DivisionFiltersAndSortsJustFinishedGroupsAndAcceptsEmptyUnknownModels()
    {
        var active = DivisionTask("active", model: "new-unknown-model");
        var done = DivisionTask("done", status: WorkStatus.Ended) with { Activity = DivisionNow, EndedAt = DivisionNow };
        var old = DivisionTask("old", status: WorkStatus.Ended) with { EndedAt = DivisionNow.AddMinutes(-31) };
        var groups = WorkDivision.Build(DivisionSnapshot([done, active, old, DivisionTask("idle", status: WorkStatus.Idle)]), DivisionNow);
        Assert.Equal(new[] { "Codex:active", "Codex:done" }, groups.Select(g => g.Key)); Assert.Equal("new-unknown-model", groups[0].Manager.DisplayName);
        Assert.Empty(WorkDivision.Build(DivisionSnapshot([]), DivisionNow));
        Assert.Equal("GPT-6.3 Astra", WorkDivision.ModelName("gpt-6.3-astra")); Assert.Equal("Sonnet 5.5", WorkDivision.ModelName("claude-sonnet-5-5"));
        Assert.Equal("具体任务", WorkDivision.OneLine("你是本轮 worker\n# 具体任务\n不要显示正文", 40));
        Assert.Equal(40, WorkDivision.OneLine(new string('长', 100), 40).Length);
    }

    [Fact]
    public void DumpWritesOnlyOnExplicitInvocationAndRefusesOverwrite()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("dump.json"); var originalExit = Environment.ExitCode;
        try
        {
            Assert.False(WorkMonitorDump.TryRun([], Paths(f))); Assert.False(File.Exists(path));
            Assert.True(WorkMonitorDump.TryRun(["--dump-work", path], Paths(f))); Assert.Equal(0, Environment.ExitCode);
            using var json = JsonDocument.Parse(File.ReadAllText(path)); Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
            Assert.True(WorkMonitorDump.TryRun(["--dump-work", path], Paths(f))); Assert.Equal(1, Environment.ExitCode);
            Assert.Equal("[]", File.ReadAllText(path));
            Assert.True(WorkMonitorDump.TryRun(["--dump-work"], Paths(f))); Assert.Equal(2, Environment.ExitCode);
        }
        finally { Environment.ExitCode = originalExit; }
    }
}
