using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Ui5LayoutTests
{
    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject =>
        PresentationTests.Tree(root).OfType<T>();
    private static TextBlock Find(DependencyObject root, string text) =>
        Visuals<TextBlock>(root).First(t => t.Text == text);
    private static double X(FrameworkElement element, Visual root) => element.TranslatePoint(new Point(), (UIElement)root).X;
    private static double Y(FrameworkElement element, Visual root) => element.TranslatePoint(new Point(), (UIElement)root).Y;
    private static double Right(FrameworkElement element, Visual root) => X(element, root) + element.ActualWidth;
    private static void Near(double expected, double actual) => Assert.InRange(actual, expected - .15, expected + .15);

    private static void OnSta(Action action) => PresentationTests.Sta(() =>
    {
        Motion.Override = false;
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        Theme.Apply("green");
        try { action(); }
        finally { Motion.Override = null; }
    });

    private static SoftSurface Layout(FrameworkElement view)
    {
        if (view is PanelView panel) panel.Render();
        if (view is LauncherView launcher) launcher.Render();
        if (view is WorkView work) work.Render();
        var root = new SoftSurface(view, "Shell", 32, new Thickness(11)) { Width = view.Width + 22 };
        root.Resources.MergedDictionaries.Add(Theme.Resources);
        root.Measure(new Size(root.Width, double.PositiveInfinity));
        root.Arrange(new Rect(0, 0, root.Width, root.DesiredSize.Height));
        root.UpdateLayout();
        return root;
    }

    [Fact]
    public void AllShellsKeepElevenDipOnBothSidesOfTheirContent() => OnSta(() =>
    {
        FrameworkElement[] views = [Fixture.Panel(), new LauncherView { Results = Fixture.Recommendations },
            new WorkView { Groups = Fixture.Groups }, new WorkView { Groups = Fixture.Groups, Detail = true }];
        foreach (var view in views)
        {
            var root = Layout(view);
            Near(11, X(view, root));
            Near(root.ActualWidth - 11, Right(view, root));
        }
    });

    // Times of any length stay whole, and the app name beside a long title is not covered by them.
    [Theory]
    [InlineData("zh", "brief")] [InlineData("zh", "detail")] [InlineData("zh", "plan")] [InlineData("zh", "solo")]
    [InlineData("en", "brief")] [InlineData("en", "detail")] [InlineData("en", "plan")] [InlineData("en", "solo")]
    public void LongTimesInTheTaskWindowAreNeverCutOff(string language, string page) => OnSta(() =>
    {
        Loc.Choose(language == "en" ? UiLanguage.English : UiLanguage.Chinese);
        try
        {
            var now = new DateTimeOffset(DateTime.Today.AddHours(23).AddMinutes(58));
            var person = new WorkPerson("Opus 5.5", "claude-opus-5-5", true, "high");
            ImmutableArray<WorkPlanStep> steps = page == "plan" ? [new("Step", WorkStatus.Doing)] : [];
            WorkGroup Group(string key, string status, int start) => new(key, "A long invented title that never fits on one line", "", "", "Nimbalyst", person, status,
                now.AddMinutes(-start), now, steps, 0, steps.Length, [new(key + "a", person, "Task", WorkStatus.RoleReview, status, now.AddMinutes(-start),
                    status == WorkStatus.Done ? now : null, WorkLink.Confirmed, "")]);
            var view = new WorkView { Detail = page is "detail" or "plan", Progress = page == "solo", Clock = () => now, Groups =
                [Group("long", WorkStatus.Active, 23 * 60 + 57), Group("yesterday", WorkStatus.Active, 25 * 60), Group("took", WorkStatus.Done, 23 * 60 + 57)] };
            if (view.Detail) { view.Select("long"); }
            var root = Layout(view);
            if (view.Detail)
                foreach (var key in new[] { "yesterday", "took" })
                {
                    Visuals<Button>(root).Where(b => AutomationProperties.GetItemStatus(b) == Loc.Get("conv.folded")).First().RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    root.Measure(new Size(root.Width, double.PositiveInfinity)); root.Arrange(new Rect(0, 0, root.Width, root.DesiredSize.Height)); root.UpdateLayout();
                }
            string[] times = [WorkText.Duration(TimeSpan.FromMinutes(23 * 60 + 57)), WorkText.Elapsed(now.AddHours(-25), now),
                WorkText.Took(now.AddMinutes(-23 * 60 - 57), now), WorkText.Started(now.AddMinutes(-23 * 60 - 57), now)];
            var shown = Visuals<TextBlock>(root).Where(t => times.Contains(t.Text)).ToArray();
            Assert.Equal(view.Detail ? 9 : 3, shown.Length);
            foreach (var text in shown)
            {
                var probe = new TextBlock { FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight, Text = text.Text };
                probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(text.ActualWidth >= probe.DesiredSize.Width - .15, $"{text.Text}: {text.ActualWidth:0.0} of {probe.DesiredSize.Width:0.0}");
            }
            if (view.Detail) return;
            var apps = Visuals<TextBlock>(root).Where(t => t.Text == "Nimbalyst").ToArray();
            Assert.Equal(3, apps.Length);
            foreach (var app in apps)
            {
                var time = shown.Single(t => Math.Abs(Y(t, root) - Y(app, root)) < 12);
                Assert.True(Right(app, root) <= X(time, root), $"{Right(app, root):0.0} is past {X(time, root):0.0} for {time.Text}");
            }
        }
        finally { Loc.Choose(UiLanguage.Chinese); }
    });

    [Fact]
    public void QuotaWeeklyFootersReachBarRightEdge() => OnSta(() =>
    {
        var root = Layout(Fixture.Panel());
        foreach (var weekly in new[] { "本周 38%", "本周 54%" })
        {
            var text = Find(root, weekly);
            var box = Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(text)));
            Assert.Equal(HorizontalAlignment.Right, text.HorizontalAlignment);
            Near(Right(Assert.IsType<Border>(box.Children[1]), root), Right(text, root));
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpandedSelectionIsAContinuousRoundedSurface(bool projects) => OnSta(() =>
    {
        var panel = Fixture.Panel();
        if (projects) { panel.State.ToggleProjects(); panel.State.ToggleProject(Fixture.Projects[0].Key); }
        else panel.State.Toggle(Fixture.Conversations[1].Key);
        var root = Layout(panel);
        var screen = Assert.IsType<SoftSurface>(panel.Children[1]);
        var row = Find(screen, projects ? "AI 小键盘" : "AI 小键盘软件改造");
        var detail = Find(root, projects ? "小键盘卡顿排查" : "规划、设计和验收");
        var selection = Assert.Single(Visuals<Border>(root), b => ReferenceEquals(b.Background, Theme.Resources["Selection"]) &&
            row.IsDescendantOf(b) && detail.IsDescendantOf(b));
        Near(13, selection.CornerRadius.TopRight);
        Near(13, selection.CornerRadius.BottomRight);
    });

    [Theory]
    [InlineData(false, "模型策略整理")]
    [InlineData(true, "记账 app")]
    public void SeparatorsAppearBetweenOrdinaryRowsOnly(bool projects, string last) => OnSta(() =>
    {
        var panel = Fixture.Panel(); if (projects) panel.State.ToggleProjects();
        var root = Layout(panel);
        var lines = Visuals<Border>(root).Where(b => b.Height == 1 && ReferenceEquals(b.Background, Theme.Resources["Line"])).ToArray();
        Assert.Equal(3, lines.Length);
        Assert.All(lines, b => Assert.True(Y(b, root) < Y(Find(root, last), root)));
    });

    [Fact]
    public void ProjectTimesAndChildArrowsAlignAndLeaveEightDipAfterIcon() => OnSta(() =>
    {
        var panel = Fixture.Panel();
        var now = DateTimeOffset.Now;
        panel.Projects = panel.Projects.SetItem(0, panel.Projects[0] with { LastUsed = now })
            .SetItem(1, panel.Projects[1] with { LastUsed = now.AddMinutes(-5) })
            .SetItem(3, panel.Projects[3] with { LastUsed = now.AddDays(-3) });
        panel.State.ToggleProjects(); panel.State.ToggleProject(panel.Projects[0].Key);
        var root = Layout(panel);
        var minutes = Find(root, "5 分钟前"); var days = Find(root, "3 天前");
        Assert.Equal(HorizontalAlignment.Right, days.HorizontalAlignment);
        Near(Right(minutes, root), Right(days, root));
        var projectRow = Assert.IsType<Grid>(days.Parent);
        var app = projectRow.Children.OfType<TextBlock>().First(t => t.Text == "Nimbalyst");
        var probe = new TextBlock { FontFamily = app.FontFamily, FontSize = app.FontSize, Text = app.Text };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(app.ActualWidth >= probe.DesiredSize.Width);
        // Chats inside a project are the same rows as in the chat list.
        var title = Find(root, "小键盘卡顿排查"); var row = Assert.IsType<Grid>(Assert.IsType<StackPanel>(title.Parent).Parent);
        Assert.Equal(2, row.Children.OfType<Viewbox>().Count());
        Assert.IsAssignableFrom<Button>(Assert.Single(Visuals<Button>(root), b => ReferenceEquals(b.Content, row)).Tag);
    });

    [Fact]
    public void BriefAlignsStatusIconTitleSubtitleTimeProgressAndWaitingTag() => OnSta(() =>
    {
        var work = new WorkView { Groups = Fixture.Groups }; var root = Layout(work);
        var title = Find(root, "AI 小键盘软件改造");
        var header = Assert.IsType<Grid>(VisualTreeHelper.GetParent(VisualTreeHelper.GetParent(title)));
        var marker = Assert.Single(header.Children.OfType<Viewbox>());
        Near(10, X(title, root) - Right(marker, root));
        var subtitle = Visuals<TextBlock>(root).First(t => t.Text.Contains("正在界面设计"));
        Near(X(title, root), X(subtitle, root));
        var time = header.Children.OfType<TextBlock>().Single();
        var progress = Find(root, "2/5");
        var bar = Visuals<Border>(root).Single(b => b.Height == 4 && Y(b, root) > Y(progress, root)
            && Y(b, root) < Y(Find(root, "模型策略整理"), root));
        Near(Right(bar, root), Right(time, root));
        Near(Right(bar, root), Right(progress, root));
        var tag = Find(root, "等你处理");
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(tag.Foreground).Color);
        Assert.Contains(Visuals<SoftSurface>(root), b => tag.IsDescendantOf(b) && ReferenceEquals(b.Background, Theme.Resources["Primary"]));
    });

    [Fact]
    public void LauncherUsesFortyDipCircleAndTwentyDipQuotaInset() => OnSta(() =>
    {
        var root = Layout(new LauncherView { Results = Fixture.Recommendations, Quotas = Fixture.Quotas });
        var icons = Visuals<KeyCapBorder>(root).Where(b => Math.Abs(b.ActualWidth - 40) < .1).ToArray();
        Assert.Equal(3, icons.Length);
        Assert.All(icons, icon => { Near(40, icon.ActualHeight); Near(20, icon.CornerRadius.TopLeft); });
        var quota = Find(root, "剩 62%");
        var ask = Visuals<Button>(root).Single(b => quota.IsDescendantOf(b));
        Near(20, Right(ask, root) - Right(quota, root));
    });

    [Fact]
    public void GreenWaitingGradientHasContrastAndAccessibleBoldLabels() => OnSta(() =>
    {
        var root = Layout(Fixture.Panel());
        var waiting = Assert.IsType<LinearGradientBrush>(Theme.Resources["Wait"]);
        Assert.All(waiting.GradientStops, stop =>
            Assert.True(Theme.Contrast("#ffffff", stop.Color.ToString()) >= 4.5));
        Assert.Equal(FontWeights.Bold, Find(root, "个人网站换首页").FontWeight);
        var app = ((StackPanel)VisualTreeHelper.GetParent(Find(root, "个人网站换首页"))).Children.OfType<Grid>().Single().Children.OfType<TextBlock>().First();
        Assert.Equal("Codex", app.Text);
        Assert.Equal(FontWeights.Bold, app.FontWeight);
    });

    [Fact]
    public void ConversationAndProjectRowsExposeNamedInvokeAndExpand() => OnSta(() =>
    {
        var panel = Fixture.Panel(); var opened = 0; panel.OpenConversation = _ => opened++;
        panel.Projects = panel.Projects.SetItem(0, panel.Projects[0] with { LastUsed = DateTimeOffset.Now });
        var root = Layout(panel);
        InvokeRow(root, "AI 小键盘软件改造 Claude 运行中 2/5");
        Assert.Equal(0, opened);
        Assert.Equal("AI 小键盘软件改造", panel.Conversations.Single(c => c.Key == panel.State.Expanded).Title);
        root.UpdateLayout();
        InvokeRow(root, "在 Claude 里打开 AI 小键盘软件改造"); Assert.Equal(1, opened);
        panel.State.ToggleProjects(); panel.Render(); root.UpdateLayout();
        InvokeRow(root, "AI 小键盘 Claude 刚刚");
        Assert.Equal(Fixture.Projects[0].Key, panel.State.ExpandedProject);
    });

    private static void InvokeRow(DependencyObject root, string name)
    {
        var button = Assert.Single(Visuals<Button>(root), b => AutomationProperties.GetName(b) == name);
        var peer = Assert.IsAssignableFrom<ButtonAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(button));
        Assert.Equal(name, peer.GetName());
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    [Fact]
    public void PanelReusesUnchangedConversationVisualsAndSkipsEqualRender() => OnSta(() =>
    {
        var metrics = new ReadMetrics();
        var panel = Fixture.Panel(); panel.Metrics = metrics;
        var root = Layout(panel);
        var title = Find(root, "AI 小键盘软件改造");
        panel.Render();
        Assert.Equal(1, metrics.Renders);
        panel.Notice = "fixture status"; panel.Render(); root.UpdateLayout();
        Assert.Same(title, Find(root, "AI 小键盘软件改造"));
        Assert.Equal(2, metrics.Renders);
    });
}
