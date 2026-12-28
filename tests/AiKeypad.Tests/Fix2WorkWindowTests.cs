using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Fix2WorkWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 14, 12, 0, 0)));
    private static string Json(object value) => JsonSerializer.Serialize(value);
    private static void OnSta(Action action) => PresentationTests.Sta(() =>
    {
        Motion.Override = false;
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        Theme.Apply("green");
        try { action(); }
        finally { Motion.Override = null; }
    });
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject => PresentationTests.Tree(root).OfType<T>();
    private static SoftSurface Layout(WorkView view)
    {
        view.Clock = () => Now; view.Render();
        var root = new SoftSurface(view, "Shell", 32, new Thickness(11)) { Width = view.Width + 22 };
        root.Resources.MergedDictionaries.Add(Theme.Resources);
        root.Measure(new Size(root.Width, double.PositiveInfinity)); root.Arrange(new Rect(0, 0, root.Width, root.DesiredSize.Height)); root.UpdateLayout();
        return root;
    }
    private static WorkPerson Person(string model = "gpt-6.1-sol") => new(WorkDivision.ModelName(model), model, true, "high");
    private static WorkAssignment Assignment(string key, string what, string status, int endedMinutesAgo = 0, WorkLink link = WorkLink.Confirmed) =>
        new(key, Person(), what, WorkStatus.RoleImplementation, status, Now.AddMinutes(-90), status == WorkStatus.Active ? null : Now.AddMinutes(-endedMinutesAgo), link, "");
    private static WorkGroup Group(string key, string status, ImmutableArray<WorkAssignment> assignments, ImmutableArray<WorkPlanStep>? plan = null, string what = "规划和验收") =>
        new(key, "任务 " + key, "", "", "Claude", Person("claude-opus-5-5"), status, Now.AddMinutes(-100), Now, plan ?? [], (plan ?? []).Count(s => s.Status == WorkStatus.Done), (plan ?? []).Length, assignments) { ManagerWhat = what };

    // ---- B1 ----
    [Fact]
    public void ClaudeTaskSummaryIgnoresCompactSummaryMetaReminderNotificationAndToolResults()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("summary.jsonl");
        string Stamp(int s) => Now.AddSeconds(s).ToString("O");
        var lines = new object[]
        {
            new { type = "user", uuid = "real", timestamp = Stamp(0), message = new { content = "# 真实任务\n正文" } },
            new { type = "user", uuid = "compact", timestamp = Stamp(1), isCompactSummary = true, isVisibleInTranscriptOnly = true, message = new { content = "This session is being continued from a previous conversation that ran out of context." } },
            new { type = "user", uuid = "meta", timestamp = Stamp(2), isMeta = true, message = new { content = "本地命令说明" } },
            new { type = "user", uuid = "reminder", timestamp = Stamp(3), message = new { content = new object[] { new { type = "text", text = "<system-reminder>规则</system-reminder>" } } } },
            new { type = "user", uuid = "note", timestamp = Stamp(4), message = new { content = "<task-notification>后台任务完成</task-notification>" } },
            new { type = "user", uuid = "result", timestamp = Stamp(5), message = new { content = new object[] { new { type = "tool_result", tool_use_id = "x", content = "结果文字" } } } }
        };
        File.WriteAllLines(path, lines.Select(Json));
        var trace = WorkMonitorParsing.Claude(path, includeDispatches: false);
        Assert.Equal("真实任务", trace.What); Assert.Equal("real", trace.Turn);
        File.AppendAllText(path, Json(new { type = "user", uuid = "mixed", timestamp = Stamp(6), message = new { content = new object[] { new { type = "text", text = "<system-reminder>规则</system-reminder>" }, new { type = "text", text = "新的真实任务" } } } }) + "\n");
        trace = WorkMonitorParsing.Claude(path, includeDispatches: false); Assert.Equal("新的真实任务", trace.What); Assert.Equal("mixed", trace.Turn);
        File.WriteAllLines(path, lines.Skip(1).Take(1).Select(Json));
        trace = WorkMonitorParsing.Claude(path, includeDispatches: false); Assert.Equal("", trace.What); Assert.Equal("", trace.Turn);
        File.WriteAllLines(path, [Json(new { type = "user", uuid = "image", timestamp = Stamp(0), message = new { content = new object[] { new { type = "image" } } } })]);
        trace = WorkMonitorParsing.Claude(path, includeDispatches: false); Assert.Equal("", trace.What); Assert.Equal("image", trace.Turn);
    }

    // ---- B2 ----
    [Fact]
    public void ManagerWithoutTaskTextPutsTheRoleOnTheFirstLineAndAnUnknownModelIsSpelledOut() => OnSta(() =>
    {
        var group = Group("Claude:m", WorkStatus.Active, [], what: "") with { Manager = new(WorkStatus.UnknownValue, "", false, "") };
        var root = Layout(new WorkView { Groups = [group], Detail = true });
        var role = Visuals<TextBlock>(root).Single(t => t.Text == "管理者");
        var lines = Assert.IsType<StackPanel>(role.Parent);
        Assert.Same(role, lines.Children[0]); Assert.Single(lines.Children);
        Assert.Contains(Visuals<TextBlock>(root), t => t.Text == "型号未知");
        Assert.DoesNotContain(Visuals<TextBlock>(root), t => t.Text.Length == 0 && t.Parent is StackPanel);
    });

    [Fact]
    public void AModelKnownOnlyFromTheThreadTableIsShownByNameNotAsUnknown() => OnSta(() =>
    {
        WorkMonitorTask Task(string model, bool fromThread) =>
            new("Codex:old", "Codex", "old", "t", @"C:\Example\P", "", "", "m", WorkStatus.Running, "", "turn", Now, []) { ModelId = model, ModelFromThread = fromThread, Source = "exec", StartedAt = Now.AddMinutes(-30), ProjectPath = @"C:\Example\P" };
        var name = WorkDivision.ModelName("gpt-6.0-terra");
        foreach (var (task, shown) in new[] { (Task("gpt-6.0-terra", true), true), (Task("", false), false) })
        {
            var group = Assert.Single(WorkDivision.Build(new([task], [], [], Now), Now));
            var root = Layout(new WorkView { Groups = [group], Detail = true });
            Assert.Equal(shown, Visuals<TextBlock>(root).Any(t => t.Text == name)); Assert.Equal(!shown, Visuals<TextBlock>(root).Any(t => t.Text == "型号未知"));
        }
    });

    // ---- B3 ----
    private static (string Subtitle, object Kind) BriefLine(WorkGroup group)
    {
        (string, object)? result = null;
        OnSta(() =>
        {
            var root = Layout(new WorkView { Groups = [group] });
            var subtitle = Visuals<Grid>(root).First(g => g.Children.OfType<TextBlock>().Count() == 2 && g.ColumnDefinitions.Count == 2 && g.ColumnDefinitions[1].Width.IsAbsolute).Children.OfType<TextBlock>().First();
            result = (subtitle.Text, Visuals<Viewbox>(root).First(v => v.Tag is string kind && kind != "no").Tag);
        });
        return result!.Value;
    }
    [Theory]
    [InlineData(WorkStatus.Done, "已完成", "ok")]
    [InlineData(WorkStatus.Failed, "出错", "err")]
    [InlineData(WorkStatus.Aborted, "已中止", "err")]
    [InlineData(WorkStatus.Unconfirmed, "已派发，未证实", "wait")]
    public void BriefFinishedFailedAndUnprovedGroupsDoNotClaimToBeRunning(string status, string text, string icon)
    {
        var group = Group("Claude:a", status, [Assignment("a", "已做完", WorkStatus.Done, 5)]);
        var line = BriefLine(group); Assert.Equal(text, line.Subtitle); Assert.Equal(icon, line.Kind);
    }
    [Fact]
    public void BriefCountsOnlyRunningExecutorsAndNeverTheManager()
    {
        ImmutableArray<WorkPlanStep> plan = [new("查清", WorkStatus.Done), new("接进界面", WorkStatus.Doing)];
        var idle = BriefLine(Group("Claude:a", WorkStatus.Active, [Assignment("a", "已做完", WorkStatus.Done, 5)], plan));
        Assert.Equal("正在接进界面", idle.Subtitle); Assert.Equal("run", idle.Kind);
        var bare = BriefLine(Group("Claude:b", WorkStatus.Active, []));
        Assert.Equal("进行中", bare.Subtitle);
        var busy = BriefLine(Group("Claude:c", WorkStatus.Active, [Assignment("a", "做 A", WorkStatus.Active), Assignment("b", "做 B", WorkStatus.Active), Assignment("c", "做完", WorkStatus.Done, 5)], plan));
        Assert.Equal("2 个在做，正在接进界面", busy.Subtitle);
    }

    // ---- B4 ----
    [Fact]
    public void DivisionListsRunningExecutorsFirstThenTheMostRecentlyEnded()
    {
        WorkMonitorTask Task(string id, string host, string status, int started, int? ended = null, string parent = "") =>
            new(host + ":" + id, host, id, "t" + id, @"C:\Example\P", parent, "", "m", status, "", "turn", Now, [])
            { ModelId = "gpt-6.1-sol", ModelObserved = true, StartedAt = Now.AddMinutes(-started), EndedAt = ended is { } e ? Now.AddMinutes(-e) : null, ProjectPath = @"C:\Example\P", TaskTitle = "任务" + id };
        var manager = Task("m", "Claude", WorkStatus.Running, 600);
        // Keys sort a < b < c < d, so the old key order would list the day-old one first.
        var tasks = new[] { manager, Task("a", "Claude", WorkStatus.Ended, 1500, 1400, "m"), Task("b", "Claude", WorkStatus.Ended, 100, 20, "m"), Task("c", "Claude", WorkStatus.Running, 30, null, "m"), Task("d", "Claude", WorkStatus.Ended, 100, 5, "m") };
        var group = Assert.Single(WorkDivision.Build(new(tasks, [], [], Now), Now));
        Assert.Equal(new[] { "Claude:c", "Claude:d", "Claude:b", "Claude:a" }, group.Assignments.Select(a => a.Key));
    }
    [Fact]
    public void DetailShowsSixExecutorsAndFoldsTheRestUntilAsked() => OnSta(() =>
    {
        var assignments = Enumerable.Range(0, 9).Select(i => Assignment("k" + i, "做第" + i + "件", WorkStatus.Done, i + 1)).ToImmutableArray();
        var view = new WorkView { Groups = [Group("Claude:a", WorkStatus.Active, assignments)], Detail = true }; var root = Layout(view);
        for (var i = 0; i < 9; i++) Assert.Equal(i < 6, Visuals<TextBlock>(root).Any(t => t.Text == "做第" + i + "件"));
        Invoke(root, "更早的 3 个"); root.UpdateLayout();
        for (var i = 0; i < 9; i++) Assert.Contains(Visuals<TextBlock>(root), t => t.Text == "做第" + i + "件");
        Invoke(root, "收起"); root.UpdateLayout();
        Assert.DoesNotContain(Visuals<TextBlock>(root), t => t.Text == "做第8件");
    });
    [Fact]
    public void ATaskOnTheDetailPageStaysAsTheUserLeftIt() => OnSta(() =>
    {
        WorkGroup Task(string key, string status) => Group("Claude:" + key, status, [Assignment(key, "做" + key, WorkStatus.Done, 5)]) with { Title = "任务" + key };
        string? opened = null;
        var view = new WorkView { Groups = [Task("a", WorkStatus.Active), Task("b", WorkStatus.Done)], Detail = true, Open = key => opened = key }; var root = Layout(view);
        bool Shown(string key) => Visuals<TextBlock>(root).Any(t => t.Text == "做" + key);
        Button Header(string key) => Visuals<Button>(root).Single(b => AutomationProperties.GetName(b).StartsWith("任务" + key));
        Assert.True(Shown("a")); Assert.False(Shown("b"));
        // The end of the work does not close it, and new work does not open by itself.
        view.Groups = [Task("a", WorkStatus.Done), Task("b", WorkStatus.Active), Task("c", WorkStatus.Active)]; view.Render(); root.UpdateLayout();
        Assert.True(Shown("a")); Assert.False(Shown("b")); Assert.False(Shown("c"));
        Header("a").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); root.UpdateLayout(); Assert.False(Shown("a"));
        Header("b").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); root.UpdateLayout(); Assert.True(Shown("b"));
        view.Render(); root.UpdateLayout(); Assert.False(Shown("a")); Assert.True(Shown("b")); Assert.Null(opened);
        Invoke(root, Loc.Format("conv.openNamed", "Claude", "任务b")); Assert.Equal("Claude:b", opened); Assert.True(Shown("b"));
    });
    private static void Invoke(DependencyObject root, string name)
    {
        var button = Assert.Single(Visuals<Button>(root), b => AutomationProperties.GetName(b) == name);
        var peer = Assert.IsAssignableFrom<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(button));
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    // ---- B5 ----
    [Theory]
    [InlineData(0, "0 分钟")]
    [InlineData(59, "59 分钟")]
    [InlineData(60, "1 小时 0 分钟")]
    [InlineData(65, "1 小时 5 分钟")]
    [InlineData(1439, "23 小时 59 分钟")]
    public void DurationsOfAnHourOrMoreAreWrittenInHoursAndMinutes(int minutes, string expected) => Assert.Equal(expected, WorkText.Duration(TimeSpan.FromMinutes(minutes)));
    [Fact]
    public void ARunStartedADayOrMoreAgoIsWrittenAsWhenItBeganNeverAsThousandsOfMinutes()
    {
        var local = TimeZoneInfo.Local; var now = new DateTimeOffset(2026, 12, 14, 20, 0, 0, local.GetUtcOffset(new DateTime(2026, 12, 14, 20, 0, 0)));
        DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, local.GetUtcOffset(new DateTime(2026, 12, day, hour, minute, 0)));
        Assert.Equal("昨天 19:26 开始", WorkText.Elapsed(At(13, 19, 26), now));
        Assert.Equal("3 天前开始", WorkText.Elapsed(At(11, 8, 0), now));
        Assert.Equal("1 小时 34 分钟", WorkText.Elapsed(At(14, 18, 26), now));
        Assert.Equal("12 小时 34 分钟", WorkText.Elapsed(At(14, 7, 26), now));
        Assert.DoesNotContain("1746", WorkText.Elapsed(now.AddMinutes(-1746), now));
        Assert.Equal("18:26 开始，1 小时 34 分钟", WorkText.Started(At(14, 18, 26), now));
        Assert.Equal("用时 1 小时 5 分钟", WorkText.Took(now.AddMinutes(-65), now));
    }

    // ---- B6 ----
    [Fact]
    public void DetailWithoutAnyPlanHasNoPlanColumnDividerAndUsesANarrowWindow() => OnSta(() =>
    {
        var bare = new WorkView { Groups = [Group("Claude:a", WorkStatus.Active, [Assignment("a", "做事", WorkStatus.Active)])], Detail = true }; var root = Layout(bare);
        Assert.Equal(WorkView.DetailWidthWithoutPlan, bare.Width);
        Assert.DoesNotContain(Visuals<TextBlock>(root), t => t.Text == "计划");
        Assert.DoesNotContain(Visuals<Border>(root), b => b.BorderThickness == new Thickness(1, 0, 0, 0));
        var task = Visuals<TextBlock>(root).Single(t => t.Text == "做事");
        Assert.True(task.TranslatePoint(new Point(), root).X + task.ActualWidth > 300);
        ImmutableArray<WorkPlanStep> plan = [new("查清", WorkStatus.Done), new("接进界面", WorkStatus.Doing)];
        var mixed = new WorkView { Groups = [Group("Claude:a", WorkStatus.Active, [], plan), Group("Claude:b", WorkStatus.Active, [])], Detail = true }; root = Layout(mixed);
        Assert.Equal(WorkView.DetailWidth, mixed.Width);
        Assert.Single(Visuals<TextBlock>(root), t => t.Text == "计划");
        Assert.Single(Visuals<Border>(root), b => b.BorderThickness == new Thickness(1, 0, 0, 0));
    });

    // ---- B7 ----
    [Fact]
    public void StandaloneExecKeepsItsTaskTitleWhileOtherGroupsTakeTheConversationTitle()
    {
        var exec = Group("Codex:e", WorkStatus.Active, []) with { Title = "任务卡标题", IsExec = true };
        var other = Group("Claude:c", WorkStatus.Active, []) with { Title = "旧标题" };
        var named = WorkDivision.Rename([exec, other], [new(TargetApp.Codex, "e", "完整阅读并只执行 docs/…", ConversationStatus.Running, Now), new(TargetApp.Claude, "c", "对话标题", ConversationStatus.Running, Now)]);
        Assert.Equal("任务卡标题", named[0].Title); Assert.Equal("对话标题", named[1].Title);
    }
    [Fact]
    public void ExecTitleIsTheCardHeadingEvenWhenTheReferenceIsGluedToTheVerbAndFallsBackToTheFirstSentence()
    {
        using var f = new ServiceFiles(); Directory.CreateDirectory(f.FilePath("docs"));
        File.WriteAllText(f.FilePath("docs/card.md"), "# 任务卡 7：真机第二轮修复\n正文");
        Assert.Equal("真机第二轮修复", DispatchReader.Summary("完整阅读并只执行docs/card.md 的 A 到 E。", f.Root));
        Assert.Equal("真机第二轮修复", DispatchReader.Summary("完整阅读并只执行 docs/card.md 的 A 到 E。", f.Root));
        Assert.Equal("完整阅读并只执行 docs/missing.md 的 A 到 E。", DispatchReader.Summary("完整阅读并只执行 docs/missing.md 的 A 到 E。", f.Root));
        var task = new WorkMonitorTask("Codex:e", "Codex", "e", "完整阅读并只执行 docs/card.md", @"C:\Example\P", "", "", "m", WorkStatus.Running, "", "turn", Now, [])
        { ModelId = "gpt-6.1-sol", ModelObserved = true, Source = "exec", StartedAt = Now.AddMinutes(-3), ProjectPath = @"C:\Example\P", TaskTitle = "真机第二轮修复" };
        var group = Assert.Single(WorkDivision.Build(new([task], [], [], Now), Now));
        Assert.Equal("真机第二轮修复", group.Title); Assert.True(group.IsExec);
    }

    // ---- D1 ----
    [Fact]
    public void LauncherHidesOnlyAfterItWasReallyActivated()
    {
        var dismissal = new LauncherDismissal();
        dismissal.Shown(); Assert.False(dismissal.HideOnDeactivated(busy: false));
        dismissal.Activated(); Assert.True(dismissal.HideOnDeactivated(busy: false));
        dismissal.Activated(); Assert.False(dismissal.HideOnDeactivated(busy: true));
        Assert.False(dismissal.HideOnDeactivated(busy: false));
        dismissal.Activated(); dismissal.Shown(); Assert.False(dismissal.HideOnDeactivated(busy: false));
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "AiKeypad", "LauncherWindow.cs"));
        Assert.Contains("_dismissal.HideOnDeactivated(_busy)", source); Assert.DoesNotContain("Deactivated += (_, _) => { if (!_busy) Hide(); }", source);
    }
    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build.ps1"))) directory = directory.Parent;
        return directory!.FullName;
    }

    // ---- D2 ----
    [Fact]
    public void RelativeTimeComparesLocalCalendarDaysNotMixedUtcAndLocalDates()
    {
        var local = TimeZoneInfo.Local;
        DateTimeOffset Local(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, local.GetUtcOffset(new DateTime(2026, 12, day, hour, minute, 0)));
        var now = Local(14, 21, 30);
        // The same instants written as UTC: their UTC dates differ from the local ones for part of every day.
        Assert.Equal("1 小时前", PanelPresentation.Relative(Local(14, 20, 20).ToUniversalTime(), now));
        Assert.Equal("21 小时前", PanelPresentation.Relative(Local(14, 0, 30).ToUniversalTime(), now));
        Assert.Equal("昨天", PanelPresentation.Relative(Local(13, 23, 50).ToUniversalTime(), now));
        Assert.Equal("2 天前", PanelPresentation.Relative(Local(12, 23, 50).ToUniversalTime(), now));
        Assert.Equal("3 天前", PanelPresentation.Relative(Local(11, 1, 0).ToUniversalTime(), now));
        var early = Local(14, 3, 0);
        Assert.Equal("昨天", PanelPresentation.Relative(early.AddHours(-23).ToUniversalTime(), early));
        foreach (var hours in Enumerable.Range(1, 24 * 8))
            Assert.DoesNotContain("0 天前", PanelPresentation.Relative(now.AddHours(-hours).ToUniversalTime(), now));
    }
}
