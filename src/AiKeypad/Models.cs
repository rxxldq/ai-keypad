namespace AiKeypad;

public readonly record struct TargetApp
{
    private readonly string? _id;
    internal TargetApp(string id) => _id = id.ToLowerInvariant();
    public string Id => _id ?? "";
    public static TargetApp None => default;
    public static TargetApp Claude { get; } = new("claude");
    public static TargetApp Codex { get; } = new("codex");
    public static TargetApp Nimbalyst { get; } = new("nimbalyst");
    internal static TargetApp ReadStored(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "claude" or "1" => Claude, "codex" or "2" => Codex, "nimbalyst" or "3" => Nimbalyst, _ => None
    };
    public override string ToString() => _id is null ? "None" : char.ToUpperInvariant(_id[0]) + _id[1..];
}
public enum KeyAction { NewSession, Approve, ApproveSession, ApproveAlways, Reject = 5 }
internal readonly record struct Target(nint Handle, TargetApp App)
{
    public string? ImagePath { get; init; }
    public bool IsValid => Handle != 0 && App != TargetApp.None;
}

internal static class TargetIdentity
{
    public static TargetApp FromPath(string? path) => AppDetector.Windows.Identify(AppCatalog.BuiltIns, path)?.Id ?? TargetApp.None;
}

internal static class ActionNames
{
    // The wording used inside result messages (the button captions have their own keys).
    public static string Display(this KeyAction action) => Loc.Get("action." + action.JsonKey());
    public static string JsonKey(this KeyAction action) => action switch
    {
        KeyAction.ApproveSession => "approveSession", KeyAction.ApproveAlways => "approveAlways",
        _ => action.ToString().ToLowerInvariant()
    };
}

internal interface IForeground { Target Read(); }
internal interface IInput
{
    bool ModifiersHeld();
    bool Send(ushort key, bool up);
}
internal sealed record ButtonInfo(string Name, bool Enabled, bool Offscreen, Action Invoke, object? Native = null);
internal interface IButtons
{
    IReadOnlyList<ButtonInfo> Query(nint window);
    Action? PrepareInvoke(ButtonInfo button);
}

internal static class ButtonMatcher
{
    private static readonly string[] Suffixes = [" Ctrl+Enter", " Enter", " Esc", " ⏎", " ↵"];
    public static string Normalize(string name)
    {
        var value = name.Trim();
        foreach (var suffix in Suffixes)
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return value[..^suffix.Length].TrimEnd();
        return value;
    }
    public static IReadOnlyList<ButtonInfo> Find(IReadOnlyList<ButtonInfo> buttons, IReadOnlyList<string> names) =>
        buttons.Where(b => b.Enabled && !b.Offscreen && names.Contains(Normalize(b.Name), StringComparer.OrdinalIgnoreCase)).ToArray();
}
