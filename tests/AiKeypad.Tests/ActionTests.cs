namespace AiKeypad.Tests;

public class ActionTests
{
    private static readonly Target Claude = new(123, TargetApp.Claude);
    private static readonly Target Nimbalyst = new(123, TargetApp.Nimbalyst);
    private sealed class Foreground : IForeground
    {
        public Target Current = Claude;
        public int Reads;
        public Func<int, Target>? OnRead;
        public Target Read() => OnRead?.Invoke(++Reads) ?? Current;
    }
    private sealed class Input : IInput
    {
        public bool Held;
        public readonly List<(ushort Key, bool Up)> Packets = [];
        public Func<ushort, bool, bool>? SendResult;
        public bool ModifiersHeld() => Held;
        public bool Send(ushort key, bool up) { Packets.Add((key, up)); return SendResult?.Invoke(key, up) ?? true; }
    }
    private sealed class Buttons : IButtons
    {
        public IReadOnlyList<ButtonInfo> Items = [];
        public int Queries;
        public Action? OnQuery;
        public Action? BeforeInvoke;
        public IReadOnlyList<ButtonInfo> Query(nint window) { Queries++; OnQuery?.Invoke(); return Items; }
        public Action? PrepareInvoke(ButtonInfo button)
        {
            BeforeInvoke?.Invoke();
            return button.Invoke;
        }
    }
    private static ButtonInfo Button(string name, Action invoke, bool enabled = true, bool offscreen = false) => new(name, enabled, offscreen, invoke);

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void InvokesOnlyOneEligibleMatch(int count)
    {
        var invoked = 0;
        var buttons = new Buttons { Items = Enumerable.Range(0, count).Select(_ => Button("Allow once", () => invoked++)).ToArray() };
        var runner = new ActionRunner(new Foreground(), new Input(), buttons, Labels.Defaults());
        var result = runner.Execute(Claude, KeyAction.Approve);
        Assert.Equal(count == 1 ? 1 : 0, invoked);
        Assert.Equal(count switch { 0 => "没有找到批准一次按钮", 1 => "已点击：批准一次", _ => "有多个，请手动点" }, result);
    }

    [Fact]
    public void DisabledAndOffscreenButtonsDoNotCount()
    {
        var invoked = 0;
        var buttons = new Buttons { Items = [Button("Allow once", () => invoked++, false), Button("Allow once", () => invoked++, offscreen: true), Button("Allow once", () => invoked++)] };
        var result = new ActionRunner(new Foreground(), new Input(), buttons, Labels.Defaults()).Execute(Claude, KeyAction.Approve);
        Assert.Equal("已点击：批准一次", result);
        Assert.Equal(1, invoked);
    }

    [Theory]
    [InlineData(KeyAction.NewSession)] [InlineData(KeyAction.Approve)] [InlineData(KeyAction.ApproveSession)]
    [InlineData(KeyAction.ApproveAlways)] [InlineData(KeyAction.Reject)]
    public void ManualApplicationCannotInvokeAnyAction(KeyAction action)
    {
        using var files = new ServiceFiles();
        var app = AppCatalog.CreateManual(files.FilePath("fixture-editor.exe"))!;
        var foreground = new Foreground { Current = new(123, app.Id) };
        var input = new Input();
        var buttons = new Buttons { OnQuery = () => Assert.Fail("The manual window must not be queried.") };
        var runner = new ActionRunner(foreground, input, buttons, Labels.Defaults(), describe: _ => app);
        Assert.Equal(ActionOutcome.NotAdapted, runner.ExecuteOutcome(foreground.Current, action).Id);
        Assert.Empty(input.Packets);
    }

    [Fact]
    public void TargetChangedBeforeClickSkipsQueryAndInput()
    {
        var foreground = new Foreground { Current = new(456, TargetApp.Codex) };
        var input = new Input(); var buttons = new Buttons();
        var runner = new ActionRunner(foreground, input, buttons, Labels.Defaults());
        runner.Execute(Claude, KeyAction.Approve);
        runner.Execute(Nimbalyst, KeyAction.NewSession);
        Assert.Empty(input.Packets); Assert.Equal(0, buttons.Queries);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void TargetChangedDuringQueryOrPatternAcquisitionDoesNotInvoke(bool atInvoke)
    {
        var foreground = new Foreground(); var invoked = 0;
        var buttons = new Buttons { Items = [Button("Allow once", () => invoked++)] };
        void Change() => foreground.Current = new(456, TargetApp.Claude); // Even same app, different window is rejected.
        if (atInvoke) buttons.BeforeInvoke = Change; else buttons.OnQuery = Change;
        new ActionRunner(foreground, new Input(), buttons, Labels.Defaults()).Execute(Claude, KeyAction.Approve);
        Assert.Equal(0, invoked);
    }

    [Fact]
    public void ForegroundChangedImmediatelyBeforeShortcutDoesNotSend()
    {
        var foreground = new Foreground { OnRead = n => n < 3 ? Nimbalyst : new(456, TargetApp.None) };
        var input = new Input();
        new ActionRunner(foreground, input, new Buttons(), Labels.Defaults()).Execute(Nimbalyst, KeyAction.NewSession);
        Assert.Empty(input.Packets);
    }

    [Fact]
    public void HeldModifierPreventsInjection()
    {
        var input = new Input { Held = true };
        var result = new ActionRunner(new Foreground { Current = Nimbalyst }, input, new Buttons(), Labels.Defaults()).Execute(Nimbalyst, KeyAction.NewSession);
        Assert.Equal("请先松开修饰键", result); Assert.Empty(input.Packets);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void MidChordFailureReleasesEveryAttemptedKeyInReverse(bool throws)
    {
        var input = new Input { SendResult = (key, up) => up || key != 0x44 ? true : throws ? throw new InvalidOperationException() : false };
        var runner = new ActionRunner(new Foreground(), input, new Buttons(), Labels.Defaults());
        Assert.False(runner.SendChord([0x11, 0x10, 0x44]));
        Assert.Equal(new (ushort, bool)[] { (0x11, false), (0x10, false), (0x44, false), (0x44, true), (0x10, true), (0x11, true) }, input.Packets);
    }

    [Fact]
    public void FailedReleaseStillReleasesOtherKeysAndRetries()
    {
        var input = new Input { SendResult = (key, up) => !(key == 0x44 && up) };
        Assert.False(new ActionRunner(new Foreground(), input, new Buttons(), Labels.Defaults()).SendChord([0x11, 0x44]));
        Assert.Equal(new (ushort, bool)[] { (0x11, false), (0x44, false), (0x44, true), (0x44, true), (0x11, true) }, input.Packets);
    }

    [Theory]
    [InlineData(KeyAction.Approve, "Allow this conversation", "Always allow")]
    [InlineData(KeyAction.ApproveSession, "Allow once", "Always allow")]
    [InlineData(KeyAction.ApproveAlways, "Allow once", "Allow this conversation")]
    public void MissingApprovalDoesNotFallBackToAnotherClass(KeyAction action, string other1, string other2)
    {
        var invoked = 0;
        var buttons = new Buttons { Items = [Button(other1, () => invoked++), Button(other2, () => invoked++)] };
        var codex = new Target(123, TargetApp.Codex);
        var input = new Input();
        var result = new ActionRunner(new Foreground { Current = codex }, input, buttons, Labels.Defaults()).Execute(codex, action);
        Assert.Equal("没有找到" + action.Display() + "按钮", result);
        Assert.Equal(0, invoked); Assert.Empty(input.Packets);
    }

    [Fact]
    public void ChromiumSparseTreeRetriesAndUsesPopulatedResult()
    {
        var invoked = 0;
        var buttons = new Buttons();
        buttons.OnQuery = () => { if (buttons.Queries == 2) buttons.Items = [Button("Allow once", () => invoked++), .. Enumerable.Range(0, 5).Select(i => Button("Other" + i, () => { }))]; };
        new ActionRunner(new Foreground(), new Input(), buttons, Labels.Defaults()).Execute(Claude, KeyAction.Approve);
        Assert.Equal(2, buttons.Queries); Assert.Equal(1, invoked);
    }

    [Fact]
    public async Task TimeoutReturnsWithoutBlockingAndCannotInvokeLateOrRunConcurrently()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var invoked = 0;
        var buttons = new Buttons { Items = [Button("Allow once", () => invoked++)], OnQuery = () => { entered.Set(); release.Wait(); } };
        var runner = new ActionRunner(new Foreground(), new Input(), buttons, Labels.Defaults());
        var first = runner.RunAsync(Claude, KeyAction.Approve);
        try
        {
            Assert.True(entered.Wait(2000));
            Assert.Null(await runner.RunAsync(Claude, KeyAction.Reject));
            Assert.Equal("操作超时，请手动操作", await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(runner.IsBusy);
        }
        finally { release.Set(); }
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (runner.IsBusy && wait.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
        Assert.False(runner.IsBusy); Assert.Equal(0, invoked);
    }
}
