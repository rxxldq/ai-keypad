using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Immutable;

namespace AiKeypad;

public sealed record PanelSettings(bool ConversationsCollapsed = false, string QuotaSnapshotPath = "",
    string NewProjectRoot = "", bool AskOnStartup = true, string Theme = "green", bool WorkDetail = false,
    string QuotaRefreshScript = "", string RoutingLogPath = "", bool Division = true)
{
    public string NewProjectRoot { get; init; } = string.IsNullOrWhiteSpace(NewProjectRoot) ? NewProjectPlanner.DefaultRoot : NewProjectRoot;
    internal ImmutableDictionary<string, bool> AppVisibility { get; init; } = ImmutableDictionary<string, bool>.Empty;
    internal ImmutableArray<string> ManualAppPaths { get; init; } = [];
    // "system" follows the Windows display language; "zh" and "en" pin it.
    public string Language { get; init; } = "system";
    // The tutorial opens by itself until it has been closed once; a settings file written before it existed counts as seen.
    public bool GuideSeen { get; init; } = true;
    // Set once any task has shown a second executor; the "how to divide work" reminder is only for people who never had one.
    public bool DivisionSeen { get; init; }
    public bool SkillHintDismissed { get; init; }
    // What the keypad does when a big task comes up: ask each time, use the division method on its own, or only when named.
    internal DivisionStartMode DivisionStart { get; init; } = DivisionStartMode.Ask;
    // The taskbar button stays while the panel is shown; off keeps the old behaviour (only while minimized).
    public bool TaskbarIcon { get; init; } = true;
    // Off until the user turns it on: without it the program makes no network request on its own.
    public bool AutoUpdateCheck { get; init; }
}

internal enum DivisionStartMode { Ask, Auto, Manual }

internal static class DivisionStarts
{
    internal static string Name(DivisionStartMode mode) => mode switch { DivisionStartMode.Auto => "auto", DivisionStartMode.Manual => "manual", _ => "ask" };
    internal static DivisionStartMode Parse(string? text) => text switch { "auto" => DivisionStartMode.Auto, "manual" => DivisionStartMode.Manual, _ => DivisionStartMode.Ask };
}

public sealed class SettingsStore(string path)
{
    public static SettingsStore Default => new(Path.Combine(AppPaths.Root, "settings.json"));
    // No settings file means a first run: only the keypad is on and the tutorial opens once.
    internal static PanelSettings FirstRun => new(Division: false) { GuideSeen = false };
    private PanelSettings? _baseline;
    private bool? _startedWithoutFile;
    internal bool ReadFailed { get; private set; }
    public PanelSettings Load()
    {
        try
        {
            var original = LocalJsonFile.Read(path);
            if (original is null && _startedWithoutFile == false) return _baseline ??= new();
            _startedWithoutFile ??= original is null;
            var settings = original is null ? FirstRun : Decode(Parse(original));
            ReadFailed = false;
            return _baseline = settings;
        }
        catch (Exception e) when (LocalJsonFile.Failure(e))
        {
            _startedWithoutFile ??= false;
            ReadFailed = true;
            return _baseline ??= new();
        }
    }

    private static JsonObject Parse(byte[] bytes) => LocalJsonFile.Parse(bytes) as JsonObject ?? throw new JsonException();

    private static PanelSettings Decode(JsonObject doc)
    {
        var features = doc["features"] as JsonObject;
        return new PanelSettings(Setting(doc, "conversationsCollapsed", false), Setting(doc, "quotaSnapshotPath", ""),
                Setting(doc, "newProjectRoot", ""), Setting(doc, "askOnStartup", true),
                Theme.Normalize(Setting(doc, "theme", "")), Setting(doc, "workDetail", false),
                Setting(doc, "quotaRefreshScript", ""), Setting(doc, "routingLogPath", ""),
                Setting(features, "division", true))
            {
                Language = Loc.StoredName(Loc.ParseStored(Setting(doc, "language", "system"))),
                GuideSeen = Setting(doc, "guideSeen", true), DivisionSeen = Setting(doc, "divisionSeen", false),
                SkillHintDismissed = Setting(doc, "skillHintDismissed", false),
                DivisionStart = DivisionStarts.Parse(Setting(doc, "divisionStart", "ask")), TaskbarIcon = Setting(doc, "taskbarIcon", true), AutoUpdateCheck = Setting(doc, "autoUpdateCheck", false),
                AppVisibility = doc["appVisibility"] is JsonObject visibility
                    ? visibility.Where(p => p.Value is JsonValue v && v.TryGetValue<bool>(out _))
                        .ToImmutableDictionary(p => p.Key, p => p.Value!.GetValue<bool>())
                    : ImmutableDictionary<string, bool>.Empty,
                ManualAppPaths = doc["manualAppPaths"] is JsonArray paths
                    ? paths.OfType<JsonValue>().Select(p => p.TryGetValue<string>(out var value) ? value : null)
                        .OfType<string>().ToImmutableArray() : []
            };
    }
    private static T Setting<T>(JsonObject? doc, string key, T fallback) =>
        doc?[key] is JsonValue value && value.TryGetValue<T>(out var result) ? result : fallback;
    // Preserve settings owned by a future UI. No conversation titles or input text are stored.
    public void Save(PanelSettings settings) => TrySave(settings);

    internal bool TrySave(PanelSettings settings)
    {
        try
        {
            var original = LocalJsonFile.Read(path);
            _startedWithoutFile ??= original is null;
            if (!_startedWithoutFile.Value && original is null) return false;
            var doc = original is null ? new JsonObject() : Parse(original);
            ReadFailed = false;
            var baseline = _baseline ?? (original is null ? FirstRun : Decode(doc));
            var previous = Encode(baseline);
            var next = Encode(settings);
            var changed = original is null;
            foreach (var (key, value) in next)
            {
                if (original is null && (key == "appVisibility" && settings.AppVisibility.IsEmpty ||
                    key == "manualAppPaths" && settings.ManualAppPaths.IsEmpty)) continue;
                if (original is not null && JsonNode.DeepEquals(previous[key], value)) continue;
                if (key is "features" or "appVisibility" && value is JsonObject map)
                {
                    if (doc[key] is not JsonObject) doc[key] = new JsonObject();
                    var live = (JsonObject)doc[key]!;
                    var old = (JsonObject)previous[key]!;
                    foreach (var child in map.Select(p => p.Key).Union(old.Select(p => p.Key)))
                    {
                        if (original is not null && JsonNode.DeepEquals(old[child], map[child])) continue;
                        if (map.ContainsKey(child)) live[child] = map[child]?.DeepClone();
                        else live.Remove(child);
                    }
                }
                else doc[key] = value?.DeepClone();
                changed = true;
            }
            if (changed) LocalJsonFile.Write(path, original, doc);
            _baseline = settings;
            return true;
        }
        catch (Exception e) when (LocalJsonFile.Failure(e)) { _startedWithoutFile ??= false; return false; }
    }

    private static JsonObject Encode(PanelSettings settings) => new()
    {
        ["conversationsCollapsed"] = settings.ConversationsCollapsed,
        ["quotaSnapshotPath"] = settings.QuotaSnapshotPath,
        ["newProjectRoot"] = settings.NewProjectRoot,
        ["askOnStartup"] = settings.AskOnStartup,
        ["theme"] = Theme.Normalize(settings.Theme),
        ["workDetail"] = settings.WorkDetail,
        ["quotaRefreshScript"] = settings.QuotaRefreshScript,
        ["routingLogPath"] = settings.RoutingLogPath,
        ["language"] = Loc.StoredName(Loc.ParseStored(settings.Language)),
        ["guideSeen"] = settings.GuideSeen,
        ["divisionSeen"] = settings.DivisionSeen,
        ["skillHintDismissed"] = settings.SkillHintDismissed,
        ["divisionStart"] = DivisionStarts.Name(settings.DivisionStart),
        ["taskbarIcon"] = settings.TaskbarIcon,
        ["autoUpdateCheck"] = settings.AutoUpdateCheck,
        ["features"] = new JsonObject { ["division"] = settings.Division },
        ["appVisibility"] = JsonSerializer.SerializeToNode(settings.AppVisibility),
        ["manualAppPaths"] = JsonSerializer.SerializeToNode(settings.ManualAppPaths)
    };
}
