using System.Text.Json;

namespace AiKeypad;

internal sealed class Labels
{
    internal static readonly KeyAction[] ApprovalKinds = [KeyAction.Approve, KeyAction.ApproveSession, KeyAction.ApproveAlways];
    private static readonly string[] ActionKeys = ["approve", "approveSession", "approveAlways", "reject"];
    private readonly Dictionary<string, Dictionary<string, string[]>> _values;
    private Labels(Dictionary<string, Dictionary<string, string[]>> values) => _values = values;
    public IReadOnlyList<string> For(TargetApp app, KeyAction action) => _values[app.ToString()][action.JsonKey()];

    internal static bool IsSafeApproval(KeyAction category, string name)
    {
        var value = ButtonMatcher.Normalize(name);
        bool ContainsAny(params string[] words) => words.Any(w => value.Contains(w, StringComparison.OrdinalIgnoreCase));
        // The mandated safe default "Allow" includes "all". Exclude that word only.
        var withoutAllow = value.Replace("allow", "", StringComparison.OrdinalIgnoreCase);
        bool hasAll = withoutAllow.Contains("all", StringComparison.OrdinalIgnoreCase);
        if (ContainsAny("Always ask", "Always allow options")) return false;
        return category switch
        {
            KeyAction.Approve => !hasAll && !ContainsAny("always", "始终", "总是", "session", "会话", "conversation", "对话", "全部", "所有", "chat", "task", "任务"),
            KeyAction.ApproveSession => ContainsAny("session", "chat", "task", "conversation", "会话", "对话", "任务") &&
                !hasAll && !ContainsAny("always", "始终", "总是", "全部", "所有", "any", "任何"),
            KeyAction.ApproveAlways => ContainsAny("always", "始终", "总是") &&
                !ContainsAny("all sites", "all tools", "all apps", "any website", "domain", "所有", "全部", "任何", "域名"),
            _ => false
        };
    }

    public static Labels Load(string path, out string? notice)
    {
        try { return Parse(File.ReadAllText(path), out notice); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { notice = Loc.Get("labels.missing"); return Defaults(); }
    }

    internal static Labels Parse(string json, out string? notice)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string[]>>>(json)
                ?? throw new JsonException();
            var discarded = 0;
            foreach (var app in new[] { TargetApp.Claude, TargetApp.Codex, TargetApp.Nimbalyst })
            {
                if (!values.TryGetValue(app.ToString(), out var actions) || actions is null) throw new JsonException();
                foreach (var key in ActionKeys)
                {
                    if (!actions.TryGetValue(key, out var names) || names is null || names.Any(n => n is null)) throw new JsonException();
                    actions[key] = names.Select(ButtonMatcher.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                }
                // Detect duplicates first: neither category inherits an ambiguous label.
                var duplicates = ApprovalKinds.SelectMany(k => actions[k.JsonKey()])
                    .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
                    .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var kind in ApprovalKinds)
                {
                    var before = actions[kind.JsonKey()];
                    actions[kind.JsonKey()] = before.Where(n => !string.IsNullOrWhiteSpace(n) &&
                        !duplicates.Contains(n) && IsSafeApproval(kind, n)).ToArray();
                    discarded += before.Length - actions[kind.JsonKey()].Length;
                }
                actions["reject"] = actions["reject"].Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
            }
            notice = discarded == 0 ? null : Loc.Format("labels.discarded", discarded);
            return new Labels(values);
        }
        catch (JsonException) { notice = Loc.Get("labels.corrupt"); return Defaults(); }
    }

    internal string ToJson() => JsonSerializer.Serialize(_values, new JsonSerializerOptions { WriteIndented = true });
    private static readonly Lazy<Labels> EmbeddedDefaults = new(() =>
    {
        using var stream = AppCatalog.Resource("labels.json");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), out _);
    });
    public static Labels Defaults() => EmbeddedDefaults.Value;
}
