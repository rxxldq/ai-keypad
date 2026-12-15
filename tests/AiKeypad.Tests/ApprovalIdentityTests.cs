using System.Collections.Immutable;

namespace AiKeypad.Tests;

// Fix 1 + 5: an approval key may act only on the conversation the drawer was opened for.
public sealed class ApprovalIdentityTests
{
    private static readonly Target Window = new(123, TargetApp.Claude);
    private static Conversation Claude(string id, string title, ConversationStatus status = ConversationStatus.Waiting) =>
        new(TargetApp.Claude, id, title, status, DateTimeOffset.Now);
    private sealed class Documents(params string[] names) : IWindowDocuments
    {
        public string[] Names = names;
        public IReadOnlyList<string> DocumentNames(nint window) => Names;
    }
    private sealed class Foreground : IForeground { public Target Current = Window; public Target Read() => Current; }
    private sealed class NoInput : IInput { public bool ModifiersHeld() => false; public bool Send(ushort key, bool up) => true; }
    private sealed class Buttons(Action click) : IButtons
    {
        public Action? BeforeInvoke;
        public IReadOnlyList<ButtonInfo> Query(nint window) => [new("Allow once", true, false, click)];
        public Action? PrepareInvoke(ButtonInfo button) { BeforeInvoke?.Invoke(); return button.Invoke; }
    }
    private static ApprovalGuard Guard(IWindowDocuments docs, IReadOnlyList<Conversation> known, IReadOnlyList<Conversation>? fresh = null) =>
        MainWindow.CreateApprovalGuard(docs, _ => new([], [.. fresh ?? known], []));
    private static string Run(int[] clicks, Foreground foreground, ApprovalGuard guard, Conversation expanded, Action? beforeInvoke = null)
    {
        var buttons = new Buttons(() => clicks[0]++) { BeforeInvoke = beforeInvoke };
        return new ActionRunner(foreground, new NoInput(), buttons, Labels.Defaults())
            .Execute(Window, KeyAction.Approve, precondition: ct => guard.Check(expanded, Window, ct));
    }

    [Theory]
    [InlineData("duplicate", true)]
    [InlineData("new twin", false)]
    [InlineData("last document", false)]
    public void MainWindowApprovalUsesFreshDistinctSessionsAndReadsDocumentLast(string scenario, bool allowed)
    {
        var a = Claude("a", "Original");
        var cached = new ConversationSnapshot([a], [a], []);
        var fresh = scenario == "new twin"
            ? new ConversationSnapshot([a], [a, Claude("b", "Original")], [])
            : cached;
        var docs = new Documents(scenario == "duplicate" ? "" : "Original - Claude Code");
        var clicks = new[] { 0 };
        var prepared = false;
        var reads = 0;
        var guard = MainWindow.CreateApprovalGuard(docs, _ =>
        {
            reads++;
            if (prepared && scenario == "last document") docs.Names = ["Other - Claude Code"];
            return fresh;
        });
        Run(clicks, new Foreground(), guard, a, () => prepared = true);
        Assert.Equal(allowed ? 1 : 0, clicks[0]);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void ExpandedAForegroundBDoesNotInvoke()
    {
        var a = Claude("a", "整理账单"); var b = Claude("b", "修复登录");
        var clicks = new[] { 0 };
        var result = Run(clicks, new Foreground(), Guard(new Documents("修复登录 - Claude Code"), [a, b]), a);
        Assert.Equal(0, clicks[0]); Assert.Equal("前台是另一条对话，先点开这条", result);
    }

    [Fact]
    public void ExactTitleAndSuffixInvokesAndContainsIsNotEnough()
    {
        var a = Claude("a", "整理账单"); var longer = Claude("c", "整理账单明细");
        var clicks = new[] { 0 };
        Assert.Equal("已点击：批准一次", Run(clicks, new Foreground(), Guard(new Documents("", "  整理账单   -  Claude Code "), [a, longer]), a));
        Assert.Equal(1, clicks[0]);
        // The foreground shows the longer title: a contains-match on "整理账单" must not accept it.
        Assert.Equal("前台是另一条对话，先点开这条", Run(clicks, new Foreground(), Guard(new Documents("整理账单明细 - Claude Code"), [a, longer]), a));
        Assert.Equal(1, clicks[0]);
    }

    [Fact]
    public void UnknownWithTwoWaitingConversationsDoesNotInvoke()
    {
        var a = Claude("a", "整理账单"); var b = Claude("b", "修复登录");
        var clicks = new[] { 0 };
        var result = Run(clicks, new Foreground(), Guard(new Documents(), [a, b]), a);
        Assert.Equal(0, clicks[0]); Assert.Equal("认不出当前对话，请在应用里批准", result);
    }

    [Fact]
    public void UnknownWithTheOnlyWaitingConversationInvokesAfterAFreshRead()
    {
        var a = Claude("a", "整理账单"); var b = Claude("b", "修复登录", ConversationStatus.Running);
        var stale = new[] { a, Claude("b", "修复登录") };   // the cached list still shows two waiting
        var clicks = new[] { 0 };
        Assert.Equal("已点击：批准一次", Run(clicks, new Foreground(), Guard(new Documents("无法识别"), stale, [a, b]), a));
        Assert.Equal(1, clicks[0]);
    }

    [Fact]
    public void SameTitleTwiceIsUnknownNotMatch()
    {
        var first = Claude("a", "整理账单"); var second = Claude("b", "整理账单");
        var clicks = new[] { 0 };
        Run(clicks, new Foreground(), Guard(new Documents("整理账单 - Claude Code"), [first, second]), first);
        Assert.Equal(0, clicks[0]);                           // two waiting: unknown, refused
        var running = second with { Status = ConversationStatus.Running };
        Run(clicks, new Foreground(), Guard(new Documents("整理账单 - Claude Code"), [first, second], [first, running]), first);
        Assert.Equal(1, clicks[0]);                           // unknown, but now the only waiting one
    }

    [Fact]
    public void NimbalystCannotApproveEvenIfItIsTheOnlyWaitingChat()
    {
        var chat = new Conversation(TargetApp.Nimbalyst, "one", "Fixture", ConversationStatus.Waiting, DateTimeOffset.UtcNow);
        var guard = new ApprovalGuard(new Documents(), _ => throw new InvalidOperationException("Must refuse before querying."));
        Assert.Equal(ApprovalGuard.UnknownConversation, guard.Check(chat, new(1, chat.App), default));
    }

    [Fact]
    public void WindowChangeAfterTheIdentityCheckBeforeInvokeDoesNotInvoke()
    {
        var a = Claude("a", "整理账单"); var docs = new Documents("整理账单 - Claude Code");
        var clicks = new[] { 0 };
        var result = Run(clicks, new Foreground(), Guard(docs, [a]), a, beforeInvoke: () => docs.Names = ["修复登录 - Claude Code"]);
        Assert.Equal(0, clicks[0]); Assert.Equal(ApprovalGuard.OtherConversation, result);
        var foreground = new Foreground();
        result = Run(clicks, foreground, Guard(new Documents("整理账单 - Claude Code"), [a]), a, beforeInvoke: () => foreground.Current = new(999, TargetApp.Claude));
        Assert.Equal(0, clicks[0]); Assert.Equal("目标或按钮已改变，未执行", result);
    }

    [Fact]
    public void RapidClicksRunOnceAndTheSecondSecondAfterCompletionIsIgnored()
    {
        var clicks = new ApprovalClicks(); var start = DateTimeOffset.UnixEpoch.AddHours(1);
        Assert.True(clicks.TryBegin(start)); Assert.False(clicks.TryBegin(start));      // still running
        clicks.End(start.AddMilliseconds(200));
        Assert.False(clicks.TryBegin(start.AddMilliseconds(1100)));                  // within 1 s of completion
        Assert.True(clicks.TryBegin(start.AddMilliseconds(1201)));
    }
}
