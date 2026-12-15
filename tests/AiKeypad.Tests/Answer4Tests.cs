using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AiKeypad;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Answer4Tests
{
    [Fact]
    public void PanelOmitsForegroundButtonsAndCaption() => InLanguage(UiLanguage.English, () =>
    {
        var panel = Fixture.Panel();
        panel.Target = new(1, TargetApp.Claude);
        panel.Render();
        var tree = PresentationTests.Tree(panel).ToArray();
        Assert.DoesNotContain(tree.OfType<Button>(), button =>
            AutomationProperties.GetName(button) is "Stop" or "Voice" or "Send");
        Assert.DoesNotContain(tree.OfType<TextBlock>(), text => text.Text.StartsWith("Keys control", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundButtonsAndNewChatShareOneRow(bool division) => InLanguage(UiLanguage.English, () =>
    {
        var panel = Fixture.Panel();
        panel.DivisionEnabled = division;
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
        PresentationTests.Layout(root);
        var chat = Answer3Tests.NewChatButton(panel);
        var names = new[] { Loc.Get("round.launcher"), Loc.Get("round.projects"),
            Loc.Get("round.work"), Loc.Get("work.progress.title"), Loc.Get("round.collapse") };
        var buttons = PresentationTests.Tree(panel).OfType<Button>()
            .Where(button => names.Contains(AutomationProperties.GetName(button))).ToArray();
        Assert.Equal(division ? 4 : 3, buttons.Length);
        var chatPosition = chat.TranslatePoint(new Point(0, chat.ActualHeight / 2), panel);
        var previousX = -1d;
        foreach (var button in buttons)
        {
            Assert.Same(chat.Parent, button.Parent);
            var position = button.TranslatePoint(new Point(0, button.ActualHeight / 2), panel);
            Assert.Equal(chatPosition.Y, position.Y, 4);
            Assert.InRange(position.X, previousX + 1, chatPosition.X - 1);
            previousX = position.X;
        }
        Assert.Equal(44, chat.ActualHeight);
        Assert.Equal(panel.ActualWidth, chatPosition.X + chat.ActualWidth, 4);
    });

    [Fact]
    public void NewChatIsAvailableAndOpensItsMenuWhileCollapsed() => InLanguage(UiLanguage.English, () =>
    {
        var panel = Answer3Tests.Panel(3);
        panel.State.Collapsed = true;
        panel.Render();
        var chat = Answer3Tests.NewChatButton(panel);
        Assert.True(chat.IsEnabled);
        chat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotNull(panel.NewChatMenuContent);
        panel.Notice = "A status update";
        panel.Render();
        Assert.NotNull(panel.NewChatMenuContent);
        panel.CloseNewChatMenu();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoticeReplacesTitleWithoutChangingPanelHeight(bool collapsed) => InLanguage(UiLanguage.English, () =>
    {
        var panel = Fixture.Panel();
        panel.State.Collapsed = collapsed;
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
        PresentationTests.Layout(root);
        var title = Assert.Single(((Grid)panel.Children[0]).Children.OfType<TextBlock>());
        var height = panel.ActualHeight;
        Assert.Equal("AI Keypad", title.Text);

        panel.Notice = "A temporary status message long enough to exceed the width of the title bar";
        panel.Render();
        PresentationTests.Layout(root);
        Assert.Equal(panel.Notice, title.Text);
        Assert.Equal(panel.Notice, title.ToolTip);
        Assert.Equal(panel.Notice, AutomationProperties.GetName(title));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(title));
        Assert.Equal(TextWrapping.NoWrap, title.TextWrapping);
        Assert.Equal(TextTrimming.CharacterEllipsis, title.TextTrimming);
        Assert.Equal(Theme.Resources["InkSecondary"], title.Foreground);
        Assert.Equal(height, panel.ActualHeight);

        panel.Notice = "";
        panel.Render();
        PresentationTests.Layout(root);
        Assert.Equal("AI Keypad", title.Text);
        Assert.Equal("AI Keypad", AutomationProperties.GetName(title));
        Assert.Null(title.ToolTip);
        Assert.Equal(height, panel.ActualHeight);
    });

    [Theory]
    [InlineData(true, "新对话", "点一下，选 Claude、Codex 或 Nimbalyst。")]
    [InlineData(false, "New chat", "Click it and pick Claude, Codex or Nimbalyst.")]
    public void TutorialPageThreeDescribesNewChat(bool chinese, string title, string description) =>
        InLanguage(chinese ? UiLanguage.Chinese : UiLanguage.English, () =>
        {
            var view = new GuideView(new FakeGuideHost());
            view.Show(GuidePage.HowTo);
            var text = PresentationTests.Tree(view).OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains(title, text);
            Assert.Contains(description, text);
        });

    [Fact]
    public void RenderPanelStatesAndTutorial() => InLanguage(UiLanguage.Chinese, () =>
    {
        Motion.Override = false;
        try
        {
            const string folder = "answer4";
            foreach (var palette in Theme.Palettes)
            {
                Theme.Apply(palette.Id);
                PresentationTests.Save($"zh-{palette.Id}", Fixture.Panel(), folder);
            }
            Theme.Apply("graphite");
            Loc.Choose(UiLanguage.English);
            PresentationTests.Save("en-graphite", FixtureEn.Panel(), folder);

            Theme.Apply("green");
            Loc.Choose(UiLanguage.Chinese);
            var panel = Fixture.Panel();
            panel.State.Collapsed = true;
            PresentationTests.Save("zh-green-collapsed", panel, folder);
            panel.State.Collapsed = false;
            panel.Notice = "已打开新对话，可以在应用中继续";
            PresentationTests.Save("zh-green-notice", panel, folder);

            var guide = new GuideView(new FakeGuideHost { Detected = GuideFixture.Facts() });
            guide.Show(GuidePage.HowTo);
            PresentationTests.Save("zh-tutorial-page3", guide, folder);
        }
        finally
        {
            Theme.Apply("green");
            Motion.Override = null;
        }
    });

    private static void InLanguage(UiLanguage language, Action verify) => PresentationTests.Sta(() =>
    {
        Loc.Choose(language);
        try { verify(); }
        finally { Loc.Choose(UiLanguage.Chinese); }
    });
}
