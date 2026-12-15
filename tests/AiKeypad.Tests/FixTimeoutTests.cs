using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace AiKeypad.Tests;

public class FixTimeoutTests
{
    private static readonly Target Target = new(9876, TargetApp.Nimbalyst);
    private sealed class Foreground : IForeground { public Target Read() => Target; }
    private sealed class Input : IInput
    {
        public Action? BeforeSend;
        public readonly ConcurrentQueue<(ushort Key, bool Up)> Packets = new();
        public bool ModifiersHeld() => false;
        public bool Send(ushort key, bool up) { Packets.Enqueue((key, up)); if (!up) BeforeSend?.Invoke(); return true; }
    }
    private sealed class Buttons(Action invoke) : IButtons
    {
        public IReadOnlyList<ButtonInfo> Query(nint window) => [new("Always", true, false, invoke),
            .. Enumerable.Range(0, 5).Select(i => new ButtonInfo("Other" + i, true, false, () => { }))];
        public Action? PrepareInvoke(ButtonInfo button) => button.Invoke;
    }
    private static async Task WaitUntil(Func<bool> predicate)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate() && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
        Assert.True(predicate());
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task IssuedInvocationTimeoutWarnsAgainstRepeatingAndKeepsBusy(bool shortcut)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        void Block() { Interlocked.Increment(ref calls); entered.Set(); release.Wait(); }
        var input = new Input();
        if (shortcut) input.BeforeSend = () => { if (Interlocked.Increment(ref calls) == 1) { entered.Set(); release.Wait(); } };
        var runner = new ActionRunner(new Foreground(), input, new Buttons(Block), Labels.Defaults());
        var run = runner.RunAsync(Target, shortcut ? KeyAction.NewSession : KeyAction.ApproveAlways);
        try
        {
            Assert.True(entered.Wait(2000));
            Assert.Equal("已发出点击，应用未回应，请先查看结果", await run.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(runner.IsBusy);
            Assert.Null(await runner.RunAsync(Target, KeyAction.ApproveAlways));
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); }
        await WaitUntil(() => !runner.IsBusy);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task LateNativeCompletionAppendsFinalResult(bool fail)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var entries = new ConcurrentQueue<ActionLogEntry>();
        var runner = new ActionRunner(new Foreground(), new Input(), new Buttons(() =>
        {
            entered.Set(); release.Wait();
            if (fail) throw new InvalidOperationException();
        }), Labels.Defaults(), entries.Enqueue);
        var run = runner.RunAsync(Target, KeyAction.ApproveAlways);
        try
        {
            Assert.True(entered.Wait(2000));
            _ = await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.Set(); }
        await WaitUntil(() => !runner.IsBusy);
        var expected = fail ? "late_failure" : "late_success";
        await WaitUntil(() => entries.Count == 2);
        var pair = entries.ToArray();
        Assert.Equal(InvocationGate.IssuedTimeout, pair[0].Result);
        Assert.StartsWith(expected, pair[1].Result);
        Assert.Equal(pair[0].AttemptId, pair[1].AttemptId);
        Assert.NotEqual(Guid.Empty, pair[0].AttemptId);
        Assert.All(pair, e => { Assert.Equal(TargetApp.Nimbalyst, e.Target); Assert.Equal(KeyAction.ApproveAlways, e.Action); });
        Assert.True(pair[1].Milliseconds >= pair[0].Milliseconds);
    }

    [Fact]
    public void LogAdapterWritesAttemptIdAlongsideFinalResult()
    {
        var id = Guid.NewGuid();
        AppPaths.Log(new(id, TargetApp.Nimbalyst, KeyAction.ApproveAlways, "最终成功：已点击：始终允许", 3210));
        using var file = new FileStream(Path.Combine(AppPaths.Root, "actions.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        Assert.Contains($"[{id:N}] 最终成功：已点击：始终允许", reader.ReadToEnd());
    }

    [Fact]
    public void ExpiredGatePreventsEvenFirstKeyDown()
    {
        var gate = new InvocationGate();
        Assert.Equal(InvocationGate.QueryTimeout, gate.Expire());
        var input = new Input();
        Assert.False(new ActionRunner(new Foreground(), input, new Buttons(() => { }), Labels.Defaults()).SendChord([0x11, 0x4E], () => true, gate));
        Assert.Empty(input.Packets);
    }

    [Fact]
    public async Task ExpiryDuringFinalValidationWinsAndCannotInvoke()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gate = new InvocationGate(); var calls = 0;
        var dispatch = Task.Run(() => gate.TryInvoke(() => { entered.Set(); release.Wait(); return true; }, () => calls++));
        try
        {
            Assert.True(entered.Wait(2000));
            Assert.Equal(InvocationGate.QueryTimeout, gate.Expire());
        }
        finally { release.Set(); }
        Assert.False(await dispatch);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task IssuedMarkWinsAndTimeoutCannotClaimNothingWasSent()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gate = new InvocationGate(); var calls = 0;
        var dispatch = Task.Run(() => gate.TryInvoke(() => true, () => { calls++; entered.Set(); release.Wait(); }));
        try
        {
            Assert.True(entered.Wait(2000));
            Assert.Equal(InvocationGate.IssuedTimeout, gate.Expire());
            Assert.False(gate.TryInvoke(() => true, () => calls++));
        }
        finally { release.Set(); }
        Assert.True(await dispatch);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConcurrentTimeoutAndMarkAlwaysHaveExclusiveOutcomes()
    {
        for (var iteration = 0; iteration < 64; iteration++)
        {
            using var start = new ManualResetEventSlim();
            var gate = new InvocationGate(); var calls = 0;
            var dispatch = Task.Run(() => { start.Wait(); return gate.TryInvoke(() => true, () => Interlocked.Increment(ref calls)); });
            var timeout = Task.Run(() => { start.Wait(); return gate.Expire(); });
            start.Set();
            await Task.WhenAll(dispatch, timeout);
            Assert.Equal(await dispatch ? 1 : 0, calls);
            Assert.Equal(calls == 1 ? InvocationGate.IssuedTimeout : InvocationGate.QueryTimeout, await timeout);
        }
    }
}
