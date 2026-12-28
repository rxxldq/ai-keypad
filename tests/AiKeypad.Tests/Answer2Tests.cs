using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Answer2Tests
{
    [Theory]
    [InlineData("question")]
    [InlineData("nimbalyst approval")]
    public void WaitingRowExpandsAndItsButtonOpensTheApp(string scenario) => PresentationTests.Sta(() =>
    {
        var view = Fixture.Panel();
        var chat = view.Conversations.First() with { App = TargetApp.Nimbalyst, Status = ConversationStatus.Waiting };
        if (scenario == "question")
            chat = chat with { RecordedAsk = new("fixture", AskKind.Choice, 1) };
        view.Conversations = [chat];
        view.Groups = [];
        Conversation? opened = null;
        view.OpenConversation = c => opened = c;
        view.Render();
        var row = Assert.Single(Descendants(view).OfType<Button>(), b => b.DataContext is Conversation && b.Tag is Button);
        row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Null(opened);
        Assert.Equal(chat.Key, view.State.Expanded);
        Assert.Contains(Descendants(view).OfType<TextBlock>(), t => t.Text == Loc.Get("conv.answerThere"));
        ((Button)row.Tag).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(chat, opened);
    });

    [Theory]
    [InlineData(KeyAction.Approve)]
    [InlineData(KeyAction.Reject)]
    public async Task AnOwnWindowCanReturnFocusWithoutAnAnswerEditor(KeyAction action)
    {
        var target = new Target(1, TargetApp.Codex);
        var foreground = new FakeForeground { Current = new(2, TargetApp.None) };
        await RunAfterFocus(action, target, foreground, handle =>
        {
            Assert.Equal(target.Handle, handle);
            foreground.Current = target;
        });
        Assert.Equal(action, foreground.Executed);
    }

    [Fact]
    public void ClosingSettingsReturnsFocusBeforeApproval() => PresentationTests.Sta(() =>
    {
        var target = new Target(1, TargetApp.Codex);
        var foreground = new FakeForeground { Current = new(2, TargetApp.None) };
        var guide = new GuideWindow(new FakeGuideHost());
        guide.View.Show(GuidePage.Settings);
        guide.ReturnFocusOnClose(target.Handle, () => foreground.Current.Handle == 2, handle =>
        {
            Assert.Equal(target.Handle, handle);
            foreground.Current = target;
        });
        guide.CloseFromHost();
        Assert.Equal(target, foreground.Current);
        RunAfterFocus(KeyAction.Approve, target, foreground, _ => Assert.Fail("Settings already restored focus."))
            .GetAwaiter().GetResult();
        Assert.Equal(KeyAction.Approve, foreground.Executed);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedReturnAndThirdPartyForegroundNeverExecute(bool ownWindow)
    {
        var foreground = new FakeForeground { Current = new(ownWindow ? 2 : 3, TargetApp.None) };
        var requests = 0;
        await RunAfterFocus(KeyAction.Approve, new(1, TargetApp.Codex), foreground, _ => requests++);
        Assert.Null(foreground.Executed);
        Assert.Equal(ownWindow ? 1 : 0, requests);
    }

    private static async Task RunAfterFocus(KeyAction action, Target target, FakeForeground foreground, Action<nint> restore)
    {
        if (await MainWindow.ConfirmActionForegroundAsync(target, foreground, handle => handle == 2, restore, default))
            foreground.Executed = action;
    }

    [Theory]
    [InlineData("Project", "Project - Nimbalyst", "Another - Nimbalyst", 1, true)]
    [InlineData("Project", "Prefix Project - Nimbalyst", "project - Nimbalyst", 3, false)]
    [InlineData("Project", "Project - Nimbalyst", "Project - Nimbalyst", 3, false)]
    [InlineData(null, "Project - Nimbalyst", "Another - Nimbalyst", 3, false)]
    public void OnlyOneExactNimbalystProjectTitleOverridesFallback(string? folder, string first, string second, int handle,
        bool confirmed) =>
        Assert.Equal(((nint)handle, confirmed), DesktopActions.SelectNimbalystWindow(folder, [(1, first), (2, second)], 3));

    [Fact]
    public async Task ConfirmedNimbalystProjectSwitchIsSilent()
    {
        var desktop = new FakeDesktop();
        var action = new OpenActionService(desktop);
        var chat = new Conversation(TargetApp.Nimbalyst, "chat", "Fixture", ConversationStatus.Waiting, default,
            ProjectId: System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Project"));
        var result = await action.OpenConversationAsync(chat);
        Assert.True(result.Success);
        Assert.Equal("", result.Status);
    }

    [Fact]
    public void TutorialExplainsDirectNavigation() => PresentationTests.Sta(() =>
    {
        Loc.Choose(UiLanguage.English);
        try
        {
            Assert.Equal("When AI has a question, its row turns red. Click Open to answer.",
                Loc.Get("guide.how.waiting") + " " + Loc.Get("guide.how.waiting.desc"));
            Loc.Choose(UiLanguage.Chinese);
            Assert.Equal("AI 有问题时会标红，点“打开”去回答。",
                Loc.Get("guide.how.waiting") + Loc.Get("guide.how.waiting.desc"));
        }
        finally { Loc.Choose(UiLanguage.Chinese); }
    });

    private sealed class FakeForeground : IForeground
    {
        internal Target Current;
        internal KeyAction? Executed;
        public Target Read() => Current;
    }

    private sealed class FakeDesktop : IDesktopActions
    {
        public Task<bool> FocusExistingAsync(TargetApp app) => Task.FromResult(true);
        public Task<NimbalystFocus> FocusNimbalystAsync(string? folder)
        {
            Assert.Equal("Project", folder);
            return Task.FromResult(NimbalystFocus.Project);
        }
        public Task OpenLinkAsync(string link) => throw new InvalidOperationException();
        public Task CopyTextAsync(string text) => throw new InvalidOperationException();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }
}
