using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

// Fix 10 + 11: routes are owned by project + task + phase, and a new user message keeps the plan.
public sealed class Fix3GroupingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static WorkMonitorTask Task(string host, string id, string project, string model = "claude-fable-5-2") => new(host + ":" + id, host, id, "对话 " + id, project, "", "", "", WorkStatus.Running, "", "turn", Now, [])
    { ModelId = model, ModelObserved = true, StartedAt = Now.AddMinutes(-20), SessionStartedAt = Now.AddMinutes(-20), ProjectPath = project };
    private static WorkMonitorRoute Route(string project, string task, string phase, DateTimeOffset time) =>
        new("k:" + project + task + phase, project, task, phase, "implementation", "codex", "gpt-6.1-sol", "high", "READY", "", time);

    [Fact]
    public void TheSameTaskIdInTwoProjectsKeepsEachRouteUnderItsOwnManager()
    {
        var a = Task("Claude", "a", @"C:\Example\a") with { Dispatches = [new("ca", Now.AddMinutes(-2), "", @"C:\Example\a", "gpt-6.1-sol", "task-1", "") { Project = @"C:\Example\a", Phase = "p1" }] };
        var b = Task("Claude", "b", @"C:\Example\b") with { Dispatches = [new("cb", Now.AddMinutes(-1), "", @"C:\Example\b", "gpt-6.1-sol", "task-1", "") { Project = @"C:\Example\b", Phase = "p1" }] };
        var routeA = Route(@"C:\Example\a", "task-1", "p1", Now.AddMinutes(-3)); var routeB = Route(@"C:\Example\b", "task-1", "p1", Now.AddMinutes(-2));
        var groups = WorkDivision.Build(new([a, b], [routeA, routeB], [], Now), Now);
        Assert.Equal(["route:" + routeA.Key], groups.Single(g => g.Key == a.Key).Assignments.Select(x => x.Key));
        Assert.Equal(["route:" + routeB.Key], groups.Single(g => g.Key == b.Key).Assignments.Select(x => x.Key));
    }

    [Fact]
    public void AnExecutionInAnotherProjectDoesNotHideThisProjectsReadyRoute()
    {
        var manager = Task("Claude", "b", @"C:\Example\b") with { Dispatches = [new("cb", Now.AddMinutes(-3), "", @"C:\Example\b", "gpt-6.1-sol", "task-1", "") { Project = @"C:\Example\b", Phase = "p1" }] };
        var foreign = Task("Codex", "w", @"C:\Example\a", "gpt-6.1-sol") with { TaskId = "task-1", Source = "exec" };
        var route = Route(@"C:\Example\b", "task-1", "p1", Now.AddMinutes(-4));
        var group = WorkDivision.Build(new([manager, foreign], [route], [], Now), Now).Single(g => g.Key == manager.Key);
        Assert.Contains(group.Assignments, x => x.Key == "route:" + route.Key);
    }

    [Fact]
    public void ReadyIsHiddenOnlyByAnExecutionAfterItWithACompatiblePhase()
    {
        const string project = @"C:\Example\project";
        var ready = Route(project, "task-1", "p2", Now.AddMinutes(-2));
        var worker = Task("Codex", "w", project, ready.Model) with { TaskId = ready.Task, Source = "exec", Effort = ready.Effort };
        foreach (var (startOffset, phase, visible) in new[] { (-1, "p2", true), (0, "p2", true), (1, "p1", true), (1, "p2", false), (1, "", false) })
        {
            var manager = Task("Claude", "m", project) with
            {
                Dispatches = [new("exec", ready.Time.AddSeconds(-2), worker.Id, project, ready.Model, ready.Task, "") { Project = project, Phase = phase }]
            };
            var groups = WorkDivision.Build(new([manager, worker with { StartedAt = ready.Time.AddSeconds(startOffset) }], [ready], [], Now), Now);
            Assert.Equal(visible, groups.SelectMany(g => g.Assignments).Any(a => a.Key == "route:" + ready.Key));
        }
    }

    [Fact]
    public void TheDispatchRecordsProjectAndPhaseFromItsRouteCardAndSurviveTheCache()
    {
        using var f = new ServiceFiles();
        var root = Directory.CreateDirectory(f.FilePath("work")).FullName;
        File.WriteAllText(Path.Combine(root, "route.json"), JsonSerializer.Serialize(new { taskId = "task-9", phaseId = "phase-2", projectRoot = root }));
        var evidence = DispatchReader.Parse("node C:/Example/tools/route-task.cjs route.json", root, "call", DateTimeOffset.UtcNow)!;
        Assert.Equal("task-9", evidence.TaskId); Assert.Equal("phase-2", evidence.Phase); Assert.Equal(root, evidence.Project);
        var transcript = f.FilePath("t.jsonl"); var cache = f.FilePath("dispatch.json");
        File.WriteAllText(transcript, JsonSerializer.Serialize(new { type = "assistant", timestamp = DateTimeOffset.UtcNow, cwd = root, message = new { content = new[] { new { type = "tool_use", name = "Bash", id = "c1", input = new { command = "node C:/Example/tools/route-task.cjs route.json" } } } } }) + "\n");
        var scanner = new DispatchScanner(cache); Assert.Equal("phase-2", Assert.Single(scanner.Read(transcript, default)).Phase); scanner.Save();
        Assert.Equal(root, Assert.Single(new DispatchScanner(cache).Read(transcript, default)).Project);
    }
}

public sealed class Fix3ContinueTests
{
    private static string Json(object value) => JsonSerializer.Serialize(value);
    private static string At(int seconds) => DateTimeOffset.UtcNow.AddSeconds(seconds).ToString("O");

    // Fix 11: the metadata already records the "继续" message; the transcript has it too, so nothing may be cleared.
    [Theory]
    [InlineData(0)] [InlineData(3)]
    public void ContinuingAPlanedTurnKeepsPlanAndModelOnThePanelEvenBeforeTheNextAssistantRecord(int metadataLagSeconds)
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D"); var missing = f.FilePath("missing");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllLines(transcript, new object[] {
            new { type = "user", uuid = "t1", timestamp = At(-60), message = new { role = "user", content = "做大改造" } },
            new { type = "assistant", uuid = "a1", timestamp = At(-50), message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "p1", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content = "步骤1", status = "in_progress" }, new { content = "步骤2", status = "pending" } } } } } } },
            new { type = "user", uuid = "t2", timestamp = At(-10), message = new { role = "user", content = "继续" } } }.Select(Json));
        var continued = DateTimeOffset.UtcNow.AddSeconds(-10 + metadataLagSeconds);
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = DateTimeOffset.UtcNow, turnOpenAt = continued, latestUserFrameAt = continued, latestUserFrameId = "t2" }));
        var task = Assert.Single(new WorkMonitorCollector(new(missing, metadata, missing, f.FilePath("projects"), missing, missing)).Read(details: false).Tasks);
        Assert.Equal(2, task.Plan.Count); Assert.Equal("claude-opus-5-5", task.ModelId);
    }

    [Fact]
    public void MetadataTurnIdentityTakesPriorityAndAnUnseenNewTurnDropsTheOldState()
    {
        var now = DateTimeOffset.UtcNow;
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D"); var missing = f.FilePath("missing");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        var previous = now.AddSeconds(-4);
        var next = now.AddSeconds(-2);
        File.WriteAllLines(transcript, new object[] {
            new { type = "user", uuid = "old", timestamp = previous, message = new { role = "user", content = "First task" } },
            new { type = "assistant", uuid = "reply", timestamp = now.AddSeconds(-1), message = new { model = "old-model", content = new object[] { new { type = "tool_use", id = "p", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content = "Step", status = "in_progress" } } } } } } }
        }.Select(Json));
        var paths = new WorkMonitorPaths(missing, metadata, missing, f.FilePath("projects"), missing, missing);
        var meta = Path.Combine(metadata, "local_m.json");
        foreach (var (id, time, frame, retains) in new[] { ("", next, next, false), ("new", previous, previous, false),
                     ("old", now, now, true), ("", next, previous, true) })
        {
            File.WriteAllText(meta, Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = now, turnOpenAt = time, latestUserFrameAt = frame, latestUserFrameId = id }));
            var result = Assert.Single(new WorkMonitorCollector(paths).Read(details: false).Tasks);
            Assert.Equal(retains, result.ModelObserved);
            Assert.Equal(retains ? 1 : 0, result.Plan.Count);
        }
    }

    // A message sent while the AI works is stored as a queued command, never as a user record.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void AMessageSentDuringTheTurnKeepsThePlan(bool queued)
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D"); var missing = f.FilePath("missing");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        var sent = DateTimeOffset.UtcNow.AddSeconds(-20);
        File.WriteAllLines(transcript, new object[] {
            new { type = "user", uuid = "t1", timestamp = At(-60), message = new { role = "user", content = "任务" } },
            new { type = "assistant", uuid = "a1", timestamp = At(-50), message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "p1", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content = "步骤1", status = "in_progress" } } } } } } },
            new { type = "attachment", uuid = "q1", timestamp = sent, attachment = new { type = queued ? "queued_command" : "other" } } }.Select(Json));
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = DateTimeOffset.UtcNow, turnOpenAt = DateTimeOffset.UtcNow.AddSeconds(-60), latestUserFrameAt = sent }));
        var paths = new WorkMonitorPaths(missing, metadata, missing, f.FilePath("projects"), missing, missing) { TraceCache = f.FilePath("trace.json") };
        for (var round = 0; round < 2; round++) // the second reader starts from the saved checkpoint
        {
            var collector = new WorkMonitorCollector(paths); collector.InitializeCaches();
            Assert.Equal(queued ? 1 : 0, Assert.Single(collector.Read(details: false).Tasks).Plan.Count);
            collector.Flush();
        }
    }

    // The panel asks for details as soon as a chat is expanded; a chat that ended hours ago must keep its steps then.
    [Fact]
    public async Task ThePanelKeepsTheStepsOfAnOlderChatWhenDetailsAreOn()
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D"); var missing = f.FilePath("missing");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllLines(transcript, new object[] {
            new { type = "user", uuid = "t1", timestamp = At(-7200), message = new { role = "user", content = "任务" } },
            new { type = "assistant", uuid = "a1", timestamp = At(-7100), message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "p1", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content = "步骤1", status = "completed" } } } } } } } }.Select(Json));
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = At(-7000), lastTurnEdgeAt = At(-7000) }));
        await using var shared = new SharedWork(new(new(missing, metadata, missing, f.FilePath("projects"), missing, missing), TimeSpan.FromHours(1)));
        foreach (var details in new[] { false, true, false })
        {
            await shared.Service.RefreshAsync(details: details);
            Assert.Equal(1, Assert.Single(shared.ForPanel([]), g => g.Key == "Claude:m").PlanTotal);
            if (details) Assert.Empty(shared.Groups); // the work window still leaves it out
        }
    }

    [Fact]
    public void ANewerTurnKnownOnlyToTheMetadataStillStartsFromAnEmptyPlan()
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D"); var missing = f.FilePath("missing");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllLines(transcript, new object[] {
            new { type = "user", uuid = "t1", timestamp = At(-600), message = new { role = "user", content = "旧任务" } },
            new { type = "assistant", uuid = "a1", timestamp = At(-590), message = new { model = "claude-opus-5-5", content = new object[] { new { type = "tool_use", id = "p1", name = "mcp__ccd_turn__update_plan", input = new { items = new[] { new { content = "步骤1", status = "in_progress" } } } } } } } }.Select(Json));
        var newer = DateTimeOffset.UtcNow.AddSeconds(-5);
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = DateTimeOffset.UtcNow, turnOpenAt = newer, latestUserFrameAt = newer }));
        var task = Assert.Single(new WorkMonitorCollector(new(missing, metadata, missing, f.FilePath("projects"), missing, missing)).Read(details: false).Tasks);
        Assert.Empty(task.Plan);
    }
}

// Fix 17 + 18: the "未归属的派发" rows line up with the groups above and name the routed model.
[Collection("Presentation")]
public sealed class Fix3UnassignedRowTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private static IEnumerable<T> Visuals<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject => PresentationTests.Tree(root).OfType<T>();

    [Fact]
    public void ARoutedUnassignedRowShowsTheRoutedModelAndSharesTheGroupPadding()
    {
        var route = new WorkMonitorRoute("k", @"C:\Example\p", "task-1", "p1", "implementation", "codex", "gpt-6.1-sol", "high", "READY", "", Now.AddMinutes(-1));
        var groups = WorkDivision.Build(new([], [route], [], Now), Now);
        Assert.True(Assert.Single(groups).IsUnassigned);
        var name = WorkDivision.ModelName("gpt-6.1-sol");
        PresentationTests.Sta(() =>
        {
            Motion.Override = false;
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(System.Windows.Application).TypeHandle);
            Theme.Apply("green");
            try
            {
                var view = new WorkView { Groups = groups, Detail = true, Clock = () => Now }; view.Render();
                var root = new SoftSurface(view, "Shell", 32, new System.Windows.Thickness(11)) { Width = view.Width + 22 };
                root.Resources.MergedDictionaries.Add(Theme.Resources);
                root.Measure(new System.Windows.Size(root.Width, double.PositiveInfinity)); root.Arrange(new System.Windows.Rect(0, 0, root.Width, root.DesiredSize.Height)); root.UpdateLayout();
                var texts = Visuals<System.Windows.Controls.TextBlock>(root).ToArray();
                Assert.DoesNotContain(texts, t => t.Text == "型号未知");
                var model = Assert.Single(texts, t => t.Text.StartsWith(name));
                Assert.Contains(model.Inlines.OfType<System.Windows.Documents.Run>(), r => r.Text.Contains("路由"));
                System.Windows.Controls.Border? holder = null;
                for (System.Windows.DependencyObject? p = model; p is not null && holder is null; p = System.Windows.Media.VisualTreeHelper.GetParent(p))
                    if (p is System.Windows.Controls.Border { Padding.Left: > 0 } border) holder = border;
                Assert.NotNull(holder); Assert.Equal(22, holder!.Padding.Left); Assert.Equal(22, holder.Padding.Right);
                Assert.Equal(22, texts.Single(t => t.Text == "未归属的派发").Margin.Left);
            }
            finally { Motion.Override = null; }
        });
    }
}
