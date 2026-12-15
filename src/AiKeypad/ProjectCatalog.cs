using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiKeypad;

public sealed record ProjectEntry(TargetApp App, string Id, string Name, ImmutableArray<string> Keywords, string? Path,
    DateTimeOffset LastUsed, bool? DirectoryExists)
{
    public string Key => App + ":" + Id;
    public bool IsUntitled => Name.Trim().Equals("Untitled Workspace", StringComparison.OrdinalIgnoreCase) || Name.Trim().Equals("Untitled", StringComparison.OrdinalIgnoreCase);
    public bool HasMissingDirectory { get; init; }
}
public sealed record KeywordPreference(string Keyword, string ProjectKey, int Count);
public sealed record ProjectSnapshot(ImmutableArray<ProjectEntry> Projects, ImmutableArray<KeywordPreference> Preferences, ImmutableArray<TargetApp> Unavailable);

public sealed class ProjectsStore(string path)
{
    private readonly object _sync = new();
    private readonly Dictionary<(string Keyword, string ProjectKey), int> _pendingChoices = new();
    private readonly StampedSource<(ImmutableArray<ProjectEntry>, ImmutableArray<KeywordPreference>)> _cached = new();
    public static ProjectsStore Default => new(System.IO.Path.Combine(AppPaths.Root, "projects.json"));
    private static JsonObject ReadDocument(byte[]? original)
    {
        if (original is null) return new() { ["projects"] = new JsonArray(), ["preferences"] = new JsonArray() };
        var node = LocalJsonFile.Parse(original);
        // Also accept the simple array users may maintain by hand.
        return node is JsonArray array ? new() { ["projects"] = array.DeepClone(), ["preferences"] = new JsonArray() } : node?.AsObject() ?? throw new JsonException();
    }
    private static T? Value<T>(JsonNode? node) => node is JsonValue value && value.TryGetValue<T>(out var typed) ? typed : default;
    private static KeywordPreference? Preference(JsonObject item)
    {
        try
        {
            var keyword = Value<string>(item["keyword"]);
            var key = Value<string>(item["projectKey"]);
            var count = Value<int>(item["count"]);
            return !string.IsNullOrWhiteSpace(keyword) && !string.IsNullOrWhiteSpace(key) && count > 0
                ? new(keyword, key, count) : null;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return null; }
    }
    public (ImmutableArray<ProjectEntry> Projects, ImmutableArray<KeywordPreference> Preferences) Read() => Read(null);
    internal (ImmutableArray<ProjectEntry> Projects, ImmutableArray<KeywordPreference> Preferences) Read(Func<TargetApp, bool>? includes)
    {
        lock (_sync)
        {
            var (projects, preferences) = _cached.Read(LocalStamp.File(path), ReadEntries);
            return (projects.Where(p => includes?.Invoke(p.App) != false)
                .Select(p => p.Path is { } root ? p with { DirectoryExists = ProjectCatalog.ProbeDirectory(root) } : p).ToImmutableArray(), preferences);
        }
    }
    private (ImmutableArray<ProjectEntry>, ImmutableArray<KeywordPreference>) ReadEntries()
    {
        var doc = ReadDocument(LocalJsonFile.Read(path)); var projects = new List<ProjectEntry>();
        var entries = doc["projects"] as JsonArray ?? new JsonArray();
        foreach (var item in entries.OfType<JsonObject>())
        {
            try
            {
                var app = TargetApp.ReadStored(Value<string>(item["app"]));
                if (app == TargetApp.None) continue;
                var name = Value<string>(item["name"]);
                if (string.IsNullOrWhiteSpace(name)) continue;
                var root = ProjectCatalog.NormalizeCatalogPath(Value<string>(item["path"]));
                var id = Value<string>(item["id"]) ?? name;
                var keywords = (item["keywords"] as JsonArray)?.Select(Value<string>).OfType<string>().ToImmutableArray() ?? [];
                projects.Add(new(app, id, name, keywords, root, DateTimeOffset.MinValue, false));
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        }
        var preferences = (doc["preferences"] as JsonArray)?.OfType<JsonObject>().Select(Preference).OfType<KeywordPreference>().ToImmutableArray() ?? [];
        return (projects.ToImmutableArray(), preferences);
    }
    // A preference that cannot be saved (damaged, locked or read-only file) must not undo a project that already opened.
    public bool TryRecordChoice(string input, ProjectEntry project)
    {
        try { RecordChoice(input, project); return true; }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException) { return false; }
    }
    public void RecordChoice(string input, ProjectEntry project)
    {
        lock (_sync)
        {
            foreach (var token in RecommendationText.Tokens(input).Take(64))
            {
                var key = (token, project.Key);
                _pendingChoices[key] = Math.Min(10000, _pendingChoices.GetValueOrDefault(key) + 1);
            }
            if (_pendingChoices.Count == 0) return;
            var original = LocalJsonFile.Read(path);
            var doc = ReadDocument(original); var preferences = doc["preferences"] as JsonArray ?? new();
            if (doc["preferences"] is not JsonArray) doc["preferences"] = preferences;
            foreach (var (key, count) in _pendingChoices)
            {
                var match = preferences.OfType<JsonObject>().FirstOrDefault(p => Preference(p) is { } choice &&
                    choice.Keyword == key.Keyword && choice.ProjectKey == key.ProjectKey);
                if (match is null) preferences.Add(new JsonObject { ["keyword"] = key.Keyword, ["projectKey"] = key.ProjectKey, ["count"] = count });
                else match["count"] = Math.Min(10000, Math.Min(10000, Value<int>(match["count"])) + count);
            }
            LocalJsonFile.Write(path, original, doc);
            _pendingChoices.Clear();
        }
    }
}

public sealed class ProjectCatalog(string codexDatabase, string nimbalystDatabase, string nimbalystSettings, ProjectsStore store, string? claudeMetadata = null)
{
    internal ProjectsStore Store { get; } = store;
    private readonly ClaudeProjects _claude = new(claudeMetadata ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude-code-sessions"));
    private readonly SemaphoreSlim _gate = new(1);
    private sealed record CodexRows(List<Dictionary<string, string?>> Projects, List<Dictionary<string, string?>> Roots);
    private sealed record NimEntry(string Path, string Id, string Name);
    private readonly StampedSource<CodexRows> _codex = new();
    private readonly StampedSource<List<NimEntry>> _nimEntries = new();
    private readonly StampedSource<List<Dictionary<string, string?>>> _nimActivity = new();
    private ProjectSnapshot _current = new([], [], []);
    internal ReadMetrics? Metrics { get; set; }
    internal Func<TargetApp, bool>? IncludesApp { get; init; }
    public ProjectSnapshot Current => Volatile.Read(ref _current);
    public event Action<ProjectSnapshot>? Changed;
    public event Action<string>? Notice;
    public static ProjectCatalog CreateDefault() => CreateDefault(null);
    internal static ProjectCatalog CreateDefault(Func<TargetApp, bool>? includesApp)
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var nim = System.IO.Path.Combine(roaming, "@nimbalyst", "electron");
        return new(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "state_5.sqlite"),
            System.IO.Path.Combine(nim, "sqlite-db", "nimbalyst.sqlite"), System.IO.Path.Combine(nim, "app-settings.json"), ProjectsStore.Default)
            { IncludesApp = includesApp };
    }
    public Task<ProjectSnapshot> RefreshAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var projects = new List<ProjectEntry>(); var unavailable = new List<TargetApp>(); ImmutableArray<KeywordPreference> preferences = [];
            var enabled = AppCatalog.BuiltIns.Where(a => a.Has(AppCapability.Projects) && IncludesApp?.Invoke(a.Id) != false)
                .Select(a => a.Id).ToArray();
            var manual = ImmutableArray<ProjectEntry>.Empty;
            if (enabled.Length > 0)
            {
                try { (manual, preferences) = Store.Read(IncludesApp); }
                catch (Exception e) when (WorkMonitorJson.Failure(e)) { if (enabled.Contains(TargetApp.Claude)) unavailable.Add(TargetApp.Claude); }
            }
            if (!enabled.Contains(TargetApp.Claude)) projects.AddRange(manual);
            foreach (var app in enabled)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IncludesApp?.Invoke(app) == false) continue;
                using var timing = Metrics?.Track("project." + app);
                try
                {
                    if (app == TargetApp.Claude)
                    {
                        try { projects.AddRange(ClaudeProjects.Merge(manual, _claude.Read())); }
                        catch (Exception e) when (WorkMonitorJson.Failure(e))
                        {
                            projects.AddRange(manual);
                            if (!unavailable.Contains(app)) unavailable.Add(app);
                        }
                    }
                    else projects.AddRange(app == TargetApp.Codex ? ReadCodex() : ReadNimbalyst());
                }
                catch (Exception e) when (WorkMonitorJson.Failure(e)) { unavailable.Add(app); }
            }
            if (IncludesApp is { } includes)
            {
                projects.RemoveAll(p => !includes(p.App));
                unavailable.RemoveAll(app => !includes(app));
            }
            var next = new ProjectSnapshot(projects.OrderBy(p => p.IsUntitled || (p.Path is not null && p.DirectoryExists == false)).ThenByDescending(p => p.LastUsed).ToImmutableArray(), preferences, unavailable.ToImmutableArray());
            var old = Current;
            if (!Equivalent(old, next))
            {
                Volatile.Write(ref _current, next); Changed?.Invoke(next);
                var newlyUnavailable = next.Unavailable.Except(old.Unavailable).ToArray();
                if (newlyUnavailable.Length > 0) Notice?.Invoke(Loc.Format("project.unavailable", string.Join(Loc.Get("list.separator"), newlyUnavailable)));
            }
            return Current;
        }
        finally { _gate.Release(); }
    }, cancellationToken);
    private static bool Equivalent(ProjectSnapshot left, ProjectSnapshot right) => left.Unavailable.SequenceEqual(right.Unavailable) && left.Preferences.SequenceEqual(right.Preferences) &&
        left.Projects.Length == right.Projects.Length && left.Projects.Zip(right.Projects).All(pair => pair.First with { Keywords = [] } == pair.Second with { Keywords = [] } && pair.First.Keywords.SequenceEqual(pair.Second.Keywords));
    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) return null;
        return NormalizeFullPath(path);
    }
    internal static string? NormalizeCatalogPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var windowsPath = path.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(windowsPath) ||
            windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            windowsPath.StartsWith(@"\\.\", StringComparison.Ordinal)) return null;
        return NormalizeFullPath(windowsPath);
    }
    private static string? NormalizeFullPath(string path)
    {
        try { return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }
    internal static bool? ProbeDirectory(string path, Func<char, DriveType>? driveKind = null, Func<string, bool>? exists = null) =>
        SafeFiles.IsLocalAbsolute(path, driveKind, fixedOnly: true) ? (exists ?? Directory.Exists)(path) : null;
    private static HashSet<string?> Columns(LocalSqlite db, string table) => db.Query("PRAGMA table_info(" + table + ")").Select(r => r["name"]).ToHashSet();
    private static string Column(HashSet<string?> columns, params string[] names) => names.FirstOrDefault(columns.Contains) is { } name ? '"' + name + '"' : "NULL";
    private CodexRows QueryCodex()
    {
        using var db = new LocalSqlite(codexDatabase);
        var pc = Columns(db, "projects"); var rc = Columns(db, "project_roots");
        if (!pc.Contains("id") || !rc.Contains("project_id") || (!pc.Contains("name") && !pc.Contains("title"))) throw new IOException();
        var rows = db.Query($"SELECT id,{Column(pc, "name", "title")} AS name,{Column(pc, "last_used_at_ms", "last_accessed_at_ms", "recency_at_ms", "updated_at_ms", "last_used_at", "updated_at")} AS activity FROM projects");
        var roots = db.Query($"SELECT project_id,{Column(rc, "path", "root_path", "root")} AS path FROM project_roots");
        return new(rows, roots);
    }
    private IReadOnlyList<ProjectEntry> ReadCodex()
    {
        var (rows, roots) = _codex.Read(LocalStamp.Database(codexDatabase), QueryCodex);
        return rows.Where(r => !string.IsNullOrWhiteSpace(r["id"])).Select(r =>
        {
            var id = r["id"]!;
            (string? Path, bool? Exists) candidate = (null, false);
            var hasCandidate = false;
            foreach (var path in roots.Where(p => p["project_id"] == id).Select(p => NormalizeCatalogPath(p["path"])).OfType<string>())
            {
                hasCandidate = true;
                var exists = ProbeDirectory(path);
                if (exists == true) { candidate = (path, true); break; }
                if (exists is null && candidate.Path is null) candidate = (path, null);
            }
            var root = candidate.Path;
            var missing = hasCandidate && root is null;
            // Project roots in the managed chat archive must always use projectId.
            if (root?.Contains(@"\.codex\.chatgpt-projects\", StringComparison.OrdinalIgnoreCase) == true) root = null;
            var value = r["activity"]; var time = ConversationRules.Time(value, double.TryParse(value, out var n) && n > 100_000_000_000);
            return new ProjectEntry(TargetApp.Codex, id, r["name"] ?? Loc.Get("project.untitled"), [], root, time,
                root is null ? false : candidate.Exists) { HasMissingDirectory = missing };
        }).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderByDescending(p => p.LastUsed).First()).ToArray();
    }
    private List<NimEntry> ReadNimEntries()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(nimbalystSettings));
        if (!doc.RootElement.TryGetProperty("recent", out var recent) || !recent.TryGetProperty("workspaces", out var entries) || entries.ValueKind != JsonValueKind.Array) throw new JsonException();
        var result = new List<NimEntry>();
        foreach (var item in entries.EnumerateArray())
        {
            try
            {
                var raw = item.ValueKind == JsonValueKind.String ? item.GetString() : ConversationRules.String(item, "path") ?? ConversationRules.String(item, "folderPath");
                var path = NormalizeCatalogPath(raw); if (path is null) continue;
                var id = item.ValueKind == JsonValueKind.Object ? ConversationRules.String(item, "id") ?? path : path;
                var name = item.ValueKind == JsonValueKind.Object ? ConversationRules.String(item, "name") : null;
                name ??= System.IO.Path.GetFileName(path);
                result.Add(new(path, id, name));
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        }
        return result;
    }
    private List<Dictionary<string, string?>> ReadNimActivity()
    {
        using var db = new LocalSqlite(nimbalystDatabase);
        return db.Query("SELECT workspace_id,MAX(last_activity) AS activity FROM ai_sessions GROUP BY workspace_id");
    }
    private IReadOnlyList<ProjectEntry> ReadNimbalyst()
    {
        var entries = _nimEntries.Read(LocalStamp.File(nimbalystSettings), ReadNimEntries);
        var activity = _nimActivity.Read(LocalStamp.Database(nimbalystDatabase), ReadNimActivity);
        return entries.Select(entry =>
        {
            var latest = activity.Where(a => string.Equals(a["workspace_id"], entry.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizeCatalogPath(a["workspace_id"]), entry.Path, StringComparison.OrdinalIgnoreCase))
                .Select(a => ConversationRules.Time(a["activity"])).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            return new ProjectEntry(TargetApp.Nimbalyst, entry.Id, entry.Name, [], entry.Path, latest, ProbeDirectory(entry.Path));
        }).GroupBy(p => p.Path!, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderByDescending(p => p.LastUsed).First()).ToArray();
    }
}
