using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AiKeypad;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Answer5Tests
{
    [Fact]
    public void ExpandedRecordsShowOnlyTheirConversation() => Run(() =>
    {
        var (panel, root, chat) = SetUp();
        Toggle(panel, root, chat);
        Assert.Equal(chat.Key, Assert.Single(Rows(panel)).Key);
    });

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void ExpandingPreservesPanelHeight(int count) => Run(() =>
    {
        var (panel, root, chat) = SetUp(count: count);
        var height = panel.ActualHeight;
        var listHeight = ((FrameworkElement)panel.Children[1]).ActualHeight;
        Toggle(panel, root, chat);
        Assert.Equal(height, panel.ActualHeight, 4);
        Assert.Equal(listHeight, ((FrameworkElement)panel.Children[1]).ActualHeight, 4);
    });

    [Fact]
    public void AllStepsRenderInAScrollableBodyWithFullAccessibleText() => Run(() =>
    {
        var (panel, root, chat) = SetUp();
        Toggle(panel, root, chat);
        var steps = panel.Groups.Single().PlanSteps;
        var tree = PresentationTests.Tree(panel).ToArray();
        var text = tree.OfType<TextBlock>().ToArray();
        foreach (var step in steps)
        {
            var label = Assert.Single(text, t => t.Text == step.Text);
            Assert.Equal(step.Text, Assert.IsType<TextBlock>(label.ToolTip).Text);
            Assert.Equal(step.Text, AutomationProperties.GetName(label));
            Assert.Equal(TextWrapping.Wrap, label.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
            Assert.InRange(label.ActualHeight, label.LineHeight, 3 * label.LineHeight);
        }
        Assert.DoesNotContain(text, t => t.Text == $"{steps.Length - 4} more");
        var scroll = Assert.Single(tree.OfType<ScrollViewer>(), s => s.ScrollableHeight > 0);
        var header = Assert.Single(tree.OfType<Button>(), b => b.DataContext is Conversation && b.Tag is Button);
        var top = header.TranslatePoint(new Point(), panel).Y;
        scroll.ScrollToEnd();
        PresentationTests.Layout(root);
        Assert.True(scroll.VerticalOffset > 0);
        Assert.Equal(top, header.TranslatePoint(new Point(), panel).Y, 4);
        Assert.Contains(PresentationTests.Tree(scroll).OfType<Button>(),
            b => AutomationProperties.GetName(b) == Loc.Get("division.seeAll"));
    });

    [Theory]
    [InlineData("arrow")]
    [InlineData("escape")]
    [InlineData("app-hidden")]
    public void ClosingRecordsRestoresList(string reason) => Run(() =>
    {
        var (panel, root, chat) = SetUp();
        var before = Rows(panel).Select(c => c.Key).ToArray();
        Toggle(panel, root, chat);
        if (reason == "arrow") Assert.Single(Rows(panel));
        switch (reason)
        {
            case "arrow": Toggle(panel, root, chat); break;
            case "escape":
                using (var source = new OffscreenSource())
                {
                    var key = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                        { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    Arrow(panel, chat).RaiseEvent(key);
                    Assert.True(key.Handled);
                }
                break;
            case "app-hidden":
                panel.Apps = panel.Apps.Where(app => app.Id != chat.App).ToArray();
                panel.Conversations = panel.Conversations.Where(c => c.App != chat.App).ToImmutableArray();
                break;
        }
        panel.Render();
        PresentationTests.Layout(root);
        Assert.Null(panel.State.Expanded);
        Assert.Equal(before.Where(key => reason != "app-hidden" || panel.Conversations.Any(c => c.Key == key)), Rows(panel).Select(c => c.Key));
    });

    [Theory]
    [InlineData("completed")]
    [InlineData("left the short list")]
    [InlineData("source unreadable")]
    [InlineData("app closed")]
    [InlineData("no records")]
    public void AnExpandedChatStaysOpenUntilTheUserClosesIt(string change) => Run(() =>
    {
        var (panel, root, chat) = SetUp();
        Toggle(panel, root, chat);
        switch (change)
        {
            case "completed":
                panel.Conversations = panel.Conversations.Replace(chat, chat with { Status = ConversationStatus.Completed, CompletedAt = DateTimeOffset.Now });
                break;
            case "left the short list": panel.Conversations = panel.Conversations.Remove(chat); panel.Recent = [chat]; break;
            case "source unreadable": panel.Conversations = panel.Conversations.Remove(chat); panel.Recent = []; break;
            case "app closed": panel.Conversations = panel.Conversations.Replace(chat, chat with { AppClosed = true }); break;
            case "no records": panel.Groups = []; break;
        }
        for (var i = 0; i < 3; i++) { panel.Render(); PresentationTests.Layout(root); }
        Assert.Equal(chat.Key, panel.State.Expanded);
        Assert.Equal(chat.Key, Assert.Single(Rows(panel)).Key);
        if (change == "source unreadable") Assert.Equal(ConversationStatus.Idle, Rows(panel)[0].Status);
        if (change == "no records") Assert.Contains(PresentationTests.Tree(panel).OfType<TextBlock>(), t => t.Text == Loc.Get("conv.noSteps"));
        Toggle(panel, root, chat);
        Assert.Null(panel.State.Expanded);
    });

    [Fact]
    public void AnApprovalKnownOnlyToTheRecentListStaysOpen() => Run(() =>
    {
        var (panel, root, chat) = SetUp(approvalApp: TargetApp.Claude);
        Toggle(panel, root, chat);
        panel.Conversations = panel.Conversations.Remove(chat); panel.Recent = [chat];
        panel.Render(); PresentationTests.Layout(root);
        Assert.Equal(chat.Key, Assert.Single(Rows(panel)).Key);
        Assert.Contains(PresentationTests.Tree(panel).OfType<Button>(), b => b.Tag is KeyAction.Approve);
    });

    [Fact]
    public void SendingAnApprovalKeepsTheChatOpenAndOffersTheChoicesOnlyOnRequest() => Run(() =>
    {
        var (panel, root, chat) = SetUp(approvalApp: TargetApp.Claude);
        Toggle(panel, root, chat);
        panel.ApprovalSent();
        panel.Render(); PresentationTests.Layout(root);
        Assert.Equal(chat.Key, panel.State.Expanded);
        Assert.DoesNotContain(PresentationTests.Tree(panel).OfType<Button>(), b => b.Tag is KeyAction);
        Click(PresentationTests.Tree(panel).OfType<Button>().Single(b => AutomationProperties.GetName(b) == Loc.Get("approval.show")));
        PresentationTests.Layout(root);
        Assert.Contains(PresentationTests.Tree(panel).OfType<Button>(), b => b.Tag is KeyAction.Approve);
    });

    [Fact]
    public void AChangedCurrentStepShowsInTheList() => Run(() =>
    {
        var (panel, root, _) = SetUp();
        var group = panel.Groups[0];
        var index = group.PlanSteps.ToList().FindIndex(s => s.Status == WorkStatus.Doing);
        panel.Groups = [group with { PlanSteps = group.PlanSteps.SetItem(index, new("A newly worded step", WorkStatus.Doing)) }];
        panel.Render(); PresentationTests.Layout(root);
        Assert.Contains(PresentationTests.Tree(panel).OfType<TextBlock>(), t => t.Text == "A newly worded step");
    });

    [Fact]
    public void TheWindowFitsThePanel()
    {
        var source = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "../../../../..", "src", "AiKeypad"));
        Assert.DoesNotMatch("<Window[^>]* Width=", System.IO.File.ReadAllText(System.IO.Path.Combine(source, "MainWindow.xaml")));
        Assert.Contains("Width = PanelView.ShellWidth", System.IO.File.ReadAllText(System.IO.Path.Combine(source, "MainWindow.xaml.cs")));
    }

    [Fact]
    public void EveryRowExpandsAndHasItsOwnOpenButton() => Run(() =>
    {
        var (panel, root, _) = SetUp();
        panel.Groups = [];
        var opened = new List<string>();
        panel.OpenConversation = c => opened.Add(c.Key);
        panel.Render(); PresentationTests.Layout(root);
        foreach (var chat in Rows(panel))
        {
            var approval = chat.Ask?.Kind == AskKind.Approval;
            Click((Button)Arrow(panel, chat).Tag);
            Assert.Equal(chat.Key, opened[^1]);
            var count = opened.Count;
            Toggle(panel, root, chat);
            Assert.Equal(count, opened.Count);
            Assert.Equal(chat.Key, Assert.Single(Rows(panel)).Key);
            if (!approval) Assert.Equal(chat.Key, panel.State.Expanded);
            Toggle(panel, root, chat);
            Assert.Equal(5, Rows(panel).Length);
        }
        Assert.Equal(5, opened.Count);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExpandedApprovalShowsOnlyItsConversationAndFourGuardedButtons(bool claude) => Run(() =>
    {
        var (panel, root, chat) = SetUp(approvalApp: claude ? TargetApp.Claude : TargetApp.Codex);
        var before = Rows(panel).Select(c => c.Key).ToArray();
        var actions = new List<KeyAction>();
        panel.RunApproval = (action, _, _) => actions.Add(action);
        Toggle(panel, root, chat);
        Assert.Equal(chat.Key, Assert.Single(Rows(panel)).Key);
        var approved = PresentationTests.Tree(panel).OfType<Button>()
            .Where(b => b.Tag is KeyAction.Approve or KeyAction.ApproveSession or KeyAction.ApproveAlways or KeyAction.Reject).ToArray();
        Assert.Equal(4, approved.Length);
        Assert.All(approved, b => Assert.True(b.IsEnabled));
        var scroll = Assert.Single(PresentationTests.Tree(panel).OfType<ScrollViewer>());
        Assert.All(approved, button =>
            Assert.True(button.TranslatePoint(new Point(0, button.ActualHeight), scroll).Y <= scroll.ViewportHeight));
        panel.Target = default;
        panel.Render();
        PresentationTests.Layout(root);
        Assert.All(approved, b => Assert.False(b.IsEnabled));
        foreach (var button in approved) Click(button);
        Assert.Empty(actions);
        panel.Conversations = panel.Conversations.Replace(chat, chat with { RecordedAsk = null, Status = ConversationStatus.Running });
        panel.Render();
        PresentationTests.Layout(root);
        Assert.Equal(chat.Key, Assert.Single(Rows(panel)).Key);
        Assert.Equal(chat.Key, panel.State.Expanded);
        Assert.DoesNotContain(approved, b => b.IsDescendantOf(panel));
        Toggle(panel, root, chat);
        Assert.Equal(before.Length, Rows(panel).Length);
    });

    [Fact]
    public void ShortListGrowsToFitThreeStepsAndReturnsToItsOriginalHeight() => Run(() =>
    {
        var (panel, root, chat) = SetUp(count: 1);
        var height = panel.ActualHeight;
        Toggle(panel, root, chat);
        var scroll = Assert.Single(PresentationTests.Tree(panel).OfType<ScrollViewer>());
        var third = Assert.Single(PresentationTests.Tree(scroll).OfType<TextBlock>(), t => t.Text == panel.Groups[0].PlanSteps[2].Text);
        Assert.True(panel.ActualHeight > height);
        Assert.True(third.TranslatePoint(new Point(0, third.ActualHeight), scroll).Y <= scroll.ViewportHeight);
        Toggle(panel, root, chat);
        Assert.Equal(height, panel.ActualHeight, 4);
    });

    [Fact]
    public void ReturningToListRestoresItsScrollOffset() => Run(() =>
    {
        var (panel, root, chat) = SetUp();
        panel.Conversations = [chat];
        panel.ScreenMaximumHeight = 115;
        panel.Render();
        PresentationTests.Layout(root);
        var scroll = Assert.Single(PresentationTests.Tree(panel).OfType<ScrollViewer>());
        scroll.ScrollToEnd();
        PresentationTests.Layout(root);
        var offset = scroll.VerticalOffset;
        Assert.True(offset > 0);
        Toggle(panel, root, chat);
        Toggle(panel, root, chat);
        Assert.Equal(offset, Assert.Single(PresentationTests.Tree(panel).OfType<ScrollViewer>()).VerticalOffset, 4);
    });

    [Fact]
    public void RenderConversationListAndExpandedViews() => Run(() =>
    {
        try
        {
            const string folder = "answer5";
            Loc.Choose(UiLanguage.Chinese);
            var (panel, root, chat) = SetUp(chinese: true);
            PresentationTests.SaveRendered("zh-green-list", root, folder);
            Toggle(panel, root, chat);
            PresentationTests.SaveRendered("zh-green-progress", root, folder);

            (panel, root, chat) = SetUp(approvalApp: TargetApp.Claude, chinese: true);
            Toggle(panel, root, chat);
            PresentationTests.SaveRendered("zh-green-approval", root, folder);

            Loc.Choose(UiLanguage.English);
            Theme.Apply("graphite");
            (panel, root, chat) = SetUp();
            Toggle(panel, root, chat);
            PresentationTests.SaveRendered("en-graphite-progress", root, folder);
        }
        finally { Theme.Apply("green"); }
    });

    private static (PanelView Panel, FrameworkElement Root, Conversation Chat) SetUp(int count = 5,
        TargetApp? approvalApp = null, bool chinese = false)
    {
        var panel = chinese ? Fixture.Panel() : FixtureEn.Panel();
        var group = (chinese ? Fixture.LongGroups : FixtureEn.LongGroups)[0];
        var sample = panel.Conversations.First(c => c.App == TargetApp.Claude);
        var chat = sample with { App = approvalApp ?? TargetApp.Claude, Id = "answer5",
            RecordedAsk = approvalApp is null ? null : new("fixture", AskKind.Approval, 1),
            Status = approvalApp is null ? ConversationStatus.Running : ConversationStatus.Waiting };
        var steps = group.PlanSteps.SetItem(1, new(chinese
            ? "第 2 步：核对离屏渲染的列表高度、步进状态、滚动条、悬停提示、屏幕阅读器名称、双语布局及各状态的对比度"
            : "Step 2: Review the layouts, row heights, keyboard navigation, scrollbar, screen reader labels and tooltips after rendering the preview.", WorkStatus.Done))
            .Add(new(chinese ? "第 11 步：汇总核对结果" : "Step 11: Summarize the checks", WorkStatus.Todo));
        panel.Groups = [group with { Key = chat.Key, PlanSteps = steps, PlanTotal = steps.Length, Assignments = [] }];
        panel.Conversations = [chat, .. panel.Conversations.Where(c => c.Key != sample.Key).Take(count - 1)];
        panel.Target = new(1, chat.App);
        panel.ForegroundHandle = () => 1;
        panel.VerifyApproval = (_, _, _) => Task.FromResult(true);
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
        PresentationTests.Layout(root);
        return (panel, root, chat);
    }

    private static Conversation[] Rows(PanelView panel) => PresentationTests.Tree(panel).OfType<Button>()
        .Where(b => b.DataContext is Conversation && b.Tag is Button)
        .Select(b => (Conversation)b.DataContext).ToArray();

    private static Button Arrow(PanelView panel, Conversation chat) => PresentationTests.Tree(panel).OfType<Button>()
        .Single(b => b.DataContext is Conversation c && c.Key == chat.Key && b.Tag is Button);

    private static void Toggle(PanelView panel, FrameworkElement root, Conversation chat)
    {
        Click(Arrow(panel, chat));
        PresentationTests.Layout(root);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Run(Action test) => PresentationTests.Sta(() =>
    {
        var language = Loc.Choice;
        Loc.Choose(UiLanguage.English);
        Theme.Apply("green");
        Motion.Override = false;
        try { test(); }
        finally { Loc.Choose(language); Motion.Override = null; }
    });

    private sealed class OffscreenSource : PresentationSource, IDisposable
    {
        public override Visual RootVisual { get; set; } = new DrawingVisual();
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
        public void Dispose() { }
    }
}
