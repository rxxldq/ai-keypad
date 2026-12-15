using System.Diagnostics;

namespace AiKeypad;

internal sealed class ActionRunner(IForeground foreground, IInput input, IButtons buttons, Labels labels,
    Action<ActionLogEntry>? log = null, Func<TargetApp, AppDefinition?>? describe = null)
{
    private int _busy;
    private readonly Action<ActionLogEntry> _log = log ?? AppPaths.Log;
    public bool IsBusy => Volatile.Read(ref _busy) != 0;
    public event Action? BecameIdle;
    // precondition: null when the action may proceed, otherwise the refusal text. Re-run beside the final Same() check.
    public async Task<string?> RunAsync(Target displayed, KeyAction action, Func<CancellationToken, string?>? precondition = null) =>
        (await RunDetailedAsync(displayed, action, precondition).ConfigureAwait(false))?.Text;

    // The outcome carries a language-independent id beside the wording; logic and the log use the id, the panel shows the text.
    public async Task<ActionOutcome?> RunDetailedAsync(Target displayed, KeyAction action, Func<CancellationToken, string?>? precondition = null)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return null;
        var attemptId = Guid.NewGuid();
        var gate = new InvocationGate();
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var registration = timeout.Token.Register(() => { _ = gate.Expire(); });
        var clock = Stopwatch.StartNew();
        var work = Task.Run(() =>
        {
            try { return ExecuteOutcome(displayed, action, timeout.Token, clock, gate, precondition); }
            catch (Exception) { return ActionOutcome.Of(ActionOutcome.Failed); }
            finally
            {
                Volatile.Write(ref _busy, 0);
                BecameIdle?.Invoke();
            }
        });
        try
        {
            ActionOutcome? result = null;
            var expired = false;
            try { result = await work.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) { expired = true; }
            expired |= timeout.IsCancellationRequested || clock.Elapsed >= TimeSpan.FromSeconds(3);
            if (expired)
            {
                result = ActionOutcome.Of(gate.Expire());
                _log(new(attemptId, displayed.App, action, result.Value.Id, clock.ElapsedMilliseconds));
                // Register after the timeout entry: even simultaneous completion cannot reorder
                // the final entry ahead of the warning. Both entries carry the same attempt ID.
                _ = LogLateCompletionAsync();
                return result;
            }
            _log(new(attemptId, displayed.App, action, result!.Value.Id, clock.ElapsedMilliseconds));
            return result;
        }
        finally
        {
            _ = work.ContinueWith(_ => { registration.Dispose(); timeout.Dispose(); }, TaskScheduler.Default);
        }

        async Task LogLateCompletionAsync()
        {
            var final = await work.ConfigureAwait(false);
            var outcome = final.IsClicked ? "late_success:" : "late_failure:";
            _log(new(attemptId, displayed.App, action, outcome + final.Id, clock.ElapsedMilliseconds));
        }
    }

    internal string Execute(Target displayed, KeyAction action, CancellationToken cancellation = default, Stopwatch? clock = null, InvocationGate? gate = null, Func<CancellationToken, string?>? precondition = null) =>
        ExecuteOutcome(displayed, action, cancellation, clock, gate, precondition).Text;

    internal ActionOutcome ExecuteOutcome(Target displayed, KeyAction action, CancellationToken cancellation = default, Stopwatch? clock = null, InvocationGate? gate = null, Func<CancellationToken, string?>? precondition = null)
    {
        gate ??= new InvocationGate();
        clock ??= Stopwatch.StartNew();
        bool Same() => !cancellation.IsCancellationRequested && clock.Elapsed < TimeSpan.FromSeconds(3) &&
            displayed.IsValid && foreground.Read() == displayed && !cancellation.IsCancellationRequested &&
            clock.Elapsed < TimeSpan.FromSeconds(3);
        if (!Same()) return ActionOutcome.Of(ActionOutcome.TargetChanged);
        var app = describe is null ? AppCatalog.BuiltIn(displayed.App) : describe(displayed.App);
        if (app?.Supports(action) != true) return ActionOutcome.Of(ActionOutcome.NotAdapted);
        if (action == KeyAction.NewSession)
        {
            if (input.ModifiersHeld()) return ActionOutcome.Of(ActionOutcome.ModifiersHeld);
            var keys = app.Shortcuts[action.JsonKey()];
            if (!Same()) return ActionOutcome.Of(ActionOutcome.TargetChanged);
            // Recheck immediately adjacent to injection, after reading the foreground process.
            if (input.ModifiersHeld()) return ActionOutcome.Of(ActionOutcome.ModifiersHeld);
            if (!Same()) return ActionOutcome.Of(ActionOutcome.TargetChanged);
            return SendChord(keys, Same, gate) ? ActionOutcome.Of(ActionOutcome.Clicked, action) : ActionOutcome.Of(ActionOutcome.SendFailed);
        }
        string? refusal = null;
        // After acquiring the button, identity is the last read before the foreground check and native call.
        bool Ready() { refusal = precondition?.Invoke(cancellation); return refusal is null && Same(); }
        IReadOnlyList<ButtonInfo> found = [];
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (!Same()) return ActionOutcome.Of(ActionOutcome.TargetChanged);
            found = buttons.Query(displayed.Handle);
            cancellation.ThrowIfCancellationRequested();
            if (found.Count > 5 || attempt == 3) break;
            if (cancellation.WaitHandle.WaitOne(150)) cancellation.ThrowIfCancellationRequested();
        }
        var matches = ButtonMatcher.Find(found, labels.For(displayed.App, action));
        if (matches.Count == 0) return ActionOutcome.Of(ActionOutcome.ButtonMissing, action);
        if (matches.Count > 1) return ActionOutcome.Of(ActionOutcome.Multiple);
        if (!matches[0].Enabled || matches[0].Offscreen) return ActionOutcome.Of(ActionOutcome.ButtonMissing, action);
        if (!Same()) return ActionOutcome.Of(ActionOutcome.TargetChanged);
        var invoke = buttons.PrepareInvoke(matches[0]);
        return invoke is not null && gate.TryInvoke(Ready, invoke)
            ? ActionOutcome.Of(ActionOutcome.Clicked, action)
            : refusal is null ? ActionOutcome.Of(ActionOutcome.ButtonChanged) : new(ActionOutcome.Refused, refusal);
    }

    internal bool SendChord(IReadOnlyList<ushort> keys, Func<bool>? stillValid = null, InvocationGate? gate = null)
    {
        gate ??= new InvocationGate();
        var attempted = new List<ushort>();
        var released = true;
        var pressed = true;
        try
        {
            foreach (var key in keys)
            {
                if (stillValid is not null && !stillValid()) { pressed = false; break; }
                if (attempted.Count == 0)
                {
                    var sent = false;
                    if (!gate.TryInvoke(stillValid ?? (() => true), () =>
                    {
                        attempted.Add(key); // Include a failed/throwing attempt in cleanup.
                        sent = input.Send(key, false);
                    }) || !sent) { pressed = false; break; }
                }
                else
                {
                    attempted.Add(key);
                    if (!input.Send(key, false)) { pressed = false; break; }
                }
            }
        }
        catch (Exception) { pressed = false; }
        finally
        {
            foreach (var key in attempted.AsEnumerable().Reverse())
            {
                try
                {
                    if (!input.Send(key, true))
                    { released = false; _ = input.Send(key, true); }
                }
                catch (Exception)
                {
                    released = false;
                    try { _ = input.Send(key, true); } catch (Exception) { }
                }
            }
        }
        return pressed && released;
    }

}

internal readonly record struct ActionOutcome(string Id, string Text)
{
    internal const string Clicked = "clicked", TargetChanged = "target_changed", NotAdapted = "not_adapted", ModifiersHeld = "modifiers_held",
        SendFailed = "send_failed", ButtonMissing = "button_missing", Multiple = "multiple_buttons", Failed = "failed",
        QueryTimeout = InvocationGate.QueryTimeout, IssuedTimeout = InvocationGate.IssuedTimeout, ButtonChanged = "button_changed", Refused = "refused";
    internal bool IsClicked => Id == Clicked;
    internal static ActionOutcome Of(string id, KeyAction? action = null) => new(id, id switch
    {
        Clicked => Loc.Format("result.clicked", action!.Value.Display()),
        TargetChanged => Loc.Get("result.targetChanged"), NotAdapted => Loc.Get("result.notAdapted"),
        ModifiersHeld => Loc.Get("result.modifiers"), SendFailed => Loc.Get("result.sendFailed"),
        ButtonMissing => Loc.Format("result.noButton", action!.Value.Display()), Multiple => Loc.Get("result.multiple"),
        QueryTimeout => Loc.Get("result.queryTimeout"), IssuedTimeout => Loc.Get("result.issuedTimeout"),
        ButtonChanged => Loc.Get("result.buttonChanged"), _ => Loc.Get("result.failed")
    });
}
