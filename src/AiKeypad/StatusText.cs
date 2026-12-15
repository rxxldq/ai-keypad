namespace AiKeypad;

internal readonly record struct PanelStatus(Target Target, string Text, bool HasMessage);

internal static class StatusText
{
    internal static string NoTarget => Loc.Get("status.noTarget");
    internal static string Ready => Loc.Get("status.ready");
    public static PanelStatus Initial => new(default, NoTarget, false);
    public static PanelStatus ForTarget(PanelStatus current, Target target)
    {
        // Unsupported foreground windows all represent the same absence of a target.
        var effective = target.IsValid ? target : default;
        if (current.HasMessage && (!effective.IsValid || current.Target == effective)) return current;
        return new(effective, effective.IsValid ? Ready : NoTarget, false);
    }
    public static PanelStatus WithMessage(PanelStatus current, string message) => current with { Text = message, HasMessage = true };
}
