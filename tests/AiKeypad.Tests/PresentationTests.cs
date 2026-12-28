using System.Collections.Immutable;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AiKeypad;

namespace AiKeypad.Tests;

[CollectionDefinition("Presentation", DisableParallelization = true)] public sealed class PresentationCollection { }
[Collection("Presentation")]
public sealed class PresentationTests
{
    internal static void Sta(Action action)
    {
        // Registers the pack:// scheme, so one test can load themes when run alone.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        Exception? error = null; var thread = new Thread(() => { try { action(); } catch (Exception e) { error = e; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
    internal static IEnumerable<DependencyObject> Tree(DependencyObject root)
    { yield return root; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) foreach (var child in Tree(VisualTreeHelper.GetChild(root, i))) yield return child; }
    [Fact]
    public void FourPalettesHaveReadableTextAndSettingsRoundTrip()
    {
        foreach (var p in Theme.Palettes)
        {
            foreach (var back in new[] { p.GlassTop, p.GlassBottom, p.Selection })
            { Assert.True(Theme.Contrast(p.Text, back) >= 4.5, p.Id + " text"); Assert.True(Theme.Contrast(p.Secondary, back) >= 4.5, p.Id + " secondary"); }
            Assert.True(Theme.Contrast("#ffffff", p.AccentTop) >= 4.5, p.Id + " primary top");
            Assert.True(Theme.Contrast("#ffffff", p.AccentBottom) >= 4.5, p.Id + " primary bottom");
            Assert.True(Theme.Contrast(p.WaitText, p.WaitTop) >= 4.5); Assert.True(Theme.Contrast(p.WaitText, p.WaitBottom) >= 4.5);
        }
        using var f = new ServiceFiles(); var store = new SettingsStore(f.FilePath("settings.json"));
        var settings = new PanelSettings(true, "quota", f.Root, false, "pink", true); store.Save(settings); Assert.Equal(settings, store.Load());
        File.WriteAllText(f.FilePath("settings.json"), "{\"theme\":\"unknown\"}"); Assert.Equal("green", store.Load().Theme); Assert.False(store.Load().WorkDetail);
    }
    [Fact]
    public void ExpansionAndProjectAssociationsUseExactState()
    {
        var state = new PanelPresentation(); var waiting = Fixture.Conversations[0]; var running = Fixture.Conversations[1];
        Assert.Null(state.Expanded); state.Toggle(waiting.Key); Assert.Equal(waiting.Key, state.Expanded);
        Assert.False(PanelPresentation.CanApprove(waiting, new(1, TargetApp.Claude))); Assert.True(PanelPresentation.CanApprove(waiting, new(2, TargetApp.Codex)));
        state.Collapsed = true; state.ToggleProjects(); Assert.False(state.Collapsed); Assert.True(state.Projects);
        var project = Fixture.Projects[0]; Assert.Single(PanelPresentation.ProjectConversations(project, Fixture.Conversations));
        Assert.Empty(PanelPresentation.ProjectConversations(project with { Id = "other", Path = @"C:\Example\another" }, Fixture.Conversations));
        var conversations = PanelPresentation.Visible(Fixture.Conversations, c => c.Key, Fixture.Conversations[^1].Key, 5).ToArray(); Assert.Equal(5, conversations.Length); Assert.Contains(Fixture.Conversations[^1], conversations);
        var projects = PanelPresentation.Visible(Fixture.Projects, p => p.Key, Fixture.Projects[^1].Key, 4).ToArray(); Assert.Equal(4, projects.Length); Assert.Contains(Fixture.Projects[^1], projects);
    }
    [Fact]
    public async Task SharedWorkPollsForUnionOfVisibleWindowsOnly()
    {
        using var f = new ServiceFiles(); var missing = f.FilePath("missing");
        await using var shared = new SharedWork(new(new(missing, missing, missing, missing, missing, missing), TimeSpan.FromHours(1)));
        foreach (var pair in new[] { (false, false), (true, false), (true, true), (false, true), (false, false) })
        { shared.SetPanel(pair.Item1); shared.SetMonitor(pair.Item2); Assert.Equal(pair.Item1 || pair.Item2, shared.Service.IsPolling); }
    }
    [Fact]
    public void KeyboardCompositionUpwardPlacementAndReducedMotion()
    {
        var state = new LauncherInputState { Composing = true }; Assert.False(state.Handle(System.Windows.Input.Key.Enter, 3)); Assert.False(state.Handle(System.Windows.Input.Key.Down, 3));
        state.Composing = false; Assert.True(state.Handle(System.Windows.Input.Key.Down, 3)); Assert.Equal(1, state.Selection); Assert.True(state.Handle(System.Windows.Input.Key.Enter, 3));
        Assert.Equal(500, WindowPlacement.ExpandedTop(850, 100, 500, 1000, 0));
        var position = WindowPlacement.Beside(900, 800, 364, 790, 600, new(0, 0, 1280, 1000)); Assert.Equal(80, position.Left); Assert.Equal(400, position.Top);
        Sta(() => { Motion.Override = false; var view = new Border(); Motion.Fade(view); Assert.Equal(1, view.Opacity); Assert.False(view.HasAnimatedProperties); Motion.Override = null; });
    }
    [Fact]
    public void RealVisualTreesOmitPathsAndUnknownFieldsAndTrimLongTitles()
    {
        Sta(() =>
        {
            Motion.Override = false;
            var panel = Fixture.Panel(); panel.Conversations = panel.Conversations.Select(c => c with { Title = @"C:\Example\private\secret.md " + new string('长', 100) }).ToImmutableArray(); panel.Render();
            var work = new WorkView { Detail = true, Groups = Fixture.Groups.Select(g => g with { Title = @"C:\Example\private\secret.md", Manager = new("config-only", "config-only", false, "") }).ToImmutableArray() }; work.Render();
            var launcher = new LauncherView { Results = [new(RecommendationKind.Project, TargetApp.Claude, @"C:\Example\private\secret", @"C:\Example\private\reason", 1)] }; launcher.Render();
            foreach (var view in new FrameworkElement[] { panel, work, launcher })
            {
                var root = RenderRoot(view, view.Width + 22); Layout(root);
                foreach (var node in Tree(root))
                {
                    var values = new[] { node is TextBlock t ? t.Text : "", node is TextBox b ? b.Text : "", node is FrameworkElement e ? e.ToolTip as string ?? "" : "", AutomationProperties.GetName(node), AutomationProperties.GetHelpText(node) };
                    foreach (var text in values) Assert.DoesNotMatch(@"[A-Za-z]:[\\/]", text);
                }
            }
            Assert.DoesNotContain(Tree(work).OfType<TextBlock>(), t => t.Text.Contains("config-only"));
            Assert.Contains(Tree(panel).OfType<TextBlock>(), t => t.TextTrimming == TextTrimming.CharacterEllipsis);
            Motion.Override = null;
        });
    }
    [Fact]
    public void ThemeUpdatesThreeExistingTreesAndExpandedPanelStillFitsShortScreen()
    {
        Sta(() =>
        {
            Motion.Override = false;
            var panel = Fixture.Panel(); panel.State.Toggle(Fixture.Conversations[0].Key);
            panel.ScreenMaximumHeight = PanelView.ScreenHeight(370); panel.Render();
            var work = new WorkView { Groups = Fixture.Groups }; work.Render(); var launcher = new LauncherView { Results = Fixture.Recommendations }; launcher.Render();
            var roots = new[] { RenderRoot(panel, PanelView.ShellWidth), RenderRoot(work, 452), RenderRoot(launcher, 620) }; foreach (var root in roots) Layout(root);
            foreach (var palette in Theme.Palettes)
            {
                Theme.Apply(palette.Id);
                foreach (var root in roots) Assert.Equal(Theme.Color(palette.GlassTop), Assert.IsType<LinearGradientBrush>(Tree(root).OfType<SoftSurface>().First(s => s.Background is LinearGradientBrush b && b.GradientStops[0].Color == Theme.Color(palette.GlassTop)).Background).GradientStops[0].Color);
            }
            Assert.True(roots[0].ActualHeight <= 370); Theme.Apply("green"); Motion.Override = null;
        });
    }
    [Fact]
    public void RenderAllApprovedStatesFromProductionControls()
    {
        Sta(() =>
        {
            Motion.Override = false;
            foreach (var palette in Theme.Palettes)
            {
                Theme.Apply(palette.Id); Save("panel-normal" + (palette.Id == "green" ? "" : "-" + palette.Id), Fixture.Panel());
            }
            Theme.Apply("green");
            var division = Fixture.Panel(); division.State.Toggle(Fixture.Conversations[1].Key); Save("panel-division", division);
            var approve = Fixture.Panel(); approve.Target = new(1, TargetApp.Codex); approve.State.Toggle(Fixture.Conversations[0].Key); Save("panel-approve", approve);
            var collapsed = Fixture.Panel(); collapsed.State.Collapsed = true; Save("panel-collapsed", collapsed);
            var quiet = Fixture.Panel(); quiet.State.Collapsed = true; quiet.Conversations = Fixture.Conversations.Where(c => c.Status == ConversationStatus.Running).ToImmutableArray(); Save("panel-collapsed-quiet", quiet);
            var empty = Fixture.Panel(); empty.Conversations = []; empty.Target = default; empty.Quotas = new([new(TargetApp.Claude, 62, 38, null, null, DateTimeOffset.Now.AddMinutes(-47), true, 47), new(TargetApp.Codex, null, null, null, null, null, true, null)], null); Save("panel-empty", empty);
            var projects = Fixture.Panel(); projects.State.ToggleProjects(); Save("panel-projects", projects); projects.State.ToggleProject(Fixture.Projects[0].Key); Save("panel-project-open", projects);
            var brief = new WorkView { Groups = Fixture.Groups }; brief.Render(); Save("work-brief", brief);
            var detail = new WorkView { Detail = true, Groups = Fixture.Groups, SelectedKey = Fixture.Conversations[1].Key }; detail.Render(); Save("work-detail", detail);
            var longWork = new WorkView { Detail = true, Groups = Fixture.LongGroups }; longWork.Render(); Save("work-detail-long", longWork);
            var launcher = new LauncherView { Quotas = Fixture.Quotas, Results = Fixture.Recommendations }; launcher.Render(); Save("launcher-empty", launcher);
            launcher.NewProject = true; launcher.Input.Text = "我想做一个记账 app 大项目"; launcher.NameBox.Text = "记账 app"; launcher.FolderBox.Text = @"C:\Example\Projects\记账 app";
            launcher.Results = [new(RecommendationKind.NewProject, TargetApp.Nimbalyst, "在 Nimbalyst 新建项目「记账 app」", "像一个要做很久的项目，适合单独开一个", 1)]; launcher.Render(); Save("launcher-new-project", launcher);
            Motion.Override = null;
        });
    }
    internal static FrameworkElement RenderRoot(FrameworkElement view, double width)
    { var root = new SoftSurface(view, "Shell", 32, view is PanelView ? PanelView.ShellPadding : new Thickness(11)) { Width = width }; root.Resources.MergedDictionaries.Add(Theme.Resources); return root; }
    internal static void Layout(FrameworkElement root)
    { root.Measure(new Size(root.Width, double.PositiveInfinity)); root.Arrange(new Rect(0, 0, root.Width, root.DesiredSize.Height)); root.UpdateLayout(); }
    internal static void Save(string name, FrameworkElement view, string folder = "")
    {
        if (view is PanelView panel) panel.Render();
        var root = RenderRoot(view, view.Width + 22); Layout(root);
        SaveRendered(name, root, folder);
        ((Border)root).Child = null;
    }
    internal static void SaveRendered(string name, FrameworkElement root, string folder)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2), (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32); bitmap.Render(root);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var repo = new DirectoryInfo(AppContext.BaseDirectory); while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "build.ps1"))) repo = repo.Parent;
        var directory = Path.Combine(repo!.FullName, ".artifacts", "ui", folder); Directory.CreateDirectory(directory);
        using var file = File.Create(Path.Combine(directory, name + ".png")); encoder.Save(file);
    }
}

internal static class Fixture
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    internal static readonly ImmutableArray<Conversation> Conversations = [
        new(TargetApp.Codex, "web", "个人网站换首页", ConversationStatus.Waiting, Now), new(TargetApp.Claude, "keypad", "AI 小键盘软件改造", ConversationStatus.Running, Now, ProjectId: "keypad"),
        new(TargetApp.Nimbalyst, "index", "同步项目索引", ConversationStatus.Error, Now), new(TargetApp.Claude, "policy", "模型策略整理", ConversationStatus.Running, Now),
        new(TargetApp.Codex, "export", "导出阅读清单", ConversationStatus.Completed, Now), new(TargetApp.Nimbalyst, "bike", "周末骑行路线", ConversationStatus.Idle, Now) ];
    internal static readonly QuotaSnapshot Quotas = new([new(TargetApp.Claude, 62, 38, null, null, Now, false, 0), new(TargetApp.Codex, 86, 54, null, null, Now, false, 0)], null);
    private static WorkPerson Person(string model, string effort = "medium") => new(WorkDivision.ModelName(model), model, true, effort);
    private static WorkAssignment Assignment(string key, string model, string what, string role, string state, int minutes, WorkLink link = WorkLink.Confirmed) =>
        new(key, Person(model, model.Contains("astra") || model.StartsWith("claude") ? "medium" : "high"), what, role, state, link == WorkLink.Unconfirmed ? null : Now.AddMinutes(-minutes), state == WorkStatus.Done ? Now : null, link, "") { DispatchedAt = link == WorkLink.Unconfirmed ? Now.AddMinutes(-1) : null };
    internal static readonly ImmutableArray<WorkGroup> Groups = [
        new("Claude:keypad", "AI 小键盘软件改造", "", "", "Claude", Person("claude-opus-5-5"), WorkStatus.Active, Now.AddMinutes(-24), Now,
            [new("查清断点和新要求", WorkStatus.Done), new("评审两版界面", WorkStatus.Done), new("界面设计", WorkStatus.Doing), new("接进正式界面", WorkStatus.Todo), new("复核并换上新版", WorkStatus.Todo)], 2, 5,
            [Assignment("data", "gpt-6.1-sol", "补全任务与分工的数据", WorkStatus.RoleImplementation, WorkStatus.Active, 12), Assignment("design", "gpt-6.3-astra", "评审两版界面", WorkStatus.RoleEvaluation, WorkStatus.Done, 6), Assignment("review", "gpt-6.1-sol", "独立复核数据部分", WorkStatus.RoleReview, WorkStatus.Unconfirmed, 0, WorkLink.Unconfirmed)]) { ManagerWhat = "规划、设计和验收" },
        new("Codex:web", "个人网站换首页", "", "", "Codex", Person("gpt-6.2-sol", "high"), WorkStatus.Waiting, Now.AddMinutes(-3), Now,
            [new("改写文案", WorkStatus.Done), new("替换图片", WorkStatus.Doing), new("检查手机显示", WorkStatus.Todo)], 1, 3,
            [Assignment("copy", "claude-sonnet-5-5", "改写首页文案", WorkStatus.RoleImplementation, WorkStatus.Done, 4)]) { ManagerWhat = "规划和验收" },
        new("Claude:policy", "模型策略整理", "", "", "Claude", Person("claude-opus-5-5"), WorkStatus.Active, Now.AddMinutes(-40), Now,
            [new("前 4 步已完成", WorkStatus.Done), new("只复核改动", WorkStatus.Doing), new("安装", WorkStatus.Todo)], 4, 6,
            [Assignment("fix", "claude-sonnet-5-5", "修复复核意见", WorkStatus.RoleImplementation, WorkStatus.Active, 8)]) { ManagerWhat = "规划和验收" } ];
    // A long-running division: nine executors (three fold away), a 1746-minute-old group and a ten-step plan.
    internal static readonly ImmutableArray<WorkGroup> LongGroups = [
        Groups[0] with
        {
            Key = "Claude:long", Title = "长时间的大改造", StartedAt = Now.AddMinutes(-1746),
            PlanSteps = Enumerable.Range(1, 10).Select(i => new WorkPlanStep("第 " + i + " 步：" + (i < 5 ? "已经完成的工作" : "后面要做的工作"), i < 5 ? WorkStatus.Done : i == 5 ? WorkStatus.Doing : WorkStatus.Todo)).ToImmutableArray(), PlanDone = 4, PlanTotal = 10,
            Assignments = Enumerable.Range(0, 9).Select(i => Assignment("long" + i, i % 2 == 0 ? "gpt-6.1-sol" : "claude-sonnet-5-5", "第 " + (i + 1) + " 项独立任务的说明", i % 3 == 0 ? WorkStatus.RoleImplementation : WorkStatus.RoleReview, i == 0 ? WorkStatus.Active : WorkStatus.Done, 20 + i * 70)).ToImmutableArray()
        },
        Groups[1] with { Key = "Codex:bare", Title = "没有计划的小任务", PlanSteps = [], PlanDone = 0, PlanTotal = 0 } ];
    internal static readonly ImmutableArray<ProjectEntry> Projects = [new(TargetApp.Claude, "keypad", "AI 小键盘", [], null, Now, true), new(TargetApp.Codex, "web", "个人网站", [], null, Now.AddMinutes(-5), true), new(TargetApp.Claude, "computer", "设备维护", [], null, Now.AddDays(-1), true), new(TargetApp.Nimbalyst, "app", "记账 app", [], null, Now.AddDays(-3), true), new(TargetApp.Claude, "job", "职业规划", [], null, Now.AddDays(-8), true)];
    internal static readonly ImmutableArray<Recommendation> Recommendations = [new(RecommendationKind.Conversation, TargetApp.Claude, "处理「校对小说第三章」", "正在等你批准", 1, Conversation: new(TargetApp.Claude, "novel", "校对小说第三章", ConversationStatus.Waiting, Now)), new(RecommendationKind.Conversation, TargetApp.Codex, "接着聊「修复首页语言切换」", "5 分钟前", 1), new(RecommendationKind.Project, TargetApp.Nimbalyst, "打开「个人网站」", "昨天用过", 1)];
    internal static PanelView Panel() => new() { Conversations = Conversations, Recent = Conversations.Add(new(TargetApp.Claude, "lag", "小键盘卡顿排查", ConversationStatus.Idle, Now.AddDays(-1), ProjectId: "keypad")), Groups = Groups.Select(g => g.Key == "Claude:keypad" ? g with { Assignments = g.Assignments.Take(2).ToImmutableArray() } : g).ToImmutableArray(), Projects = Projects, Quotas = Quotas, Target = new(1, TargetApp.Claude) };
}
