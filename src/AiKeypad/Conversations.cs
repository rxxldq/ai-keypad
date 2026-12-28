using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiKeypad;

public enum ConversationStatus { Waiting, Error, Running, Completed, Idle }
public sealed record Conversation(TargetApp App, string Id, string Title, ConversationStatus Status, DateTimeOffset Activity, DateTimeOffset? CompletedAt = null, string? ProjectId = null)
{
    public string Key => App + ":" + Id;
    internal PendingAsk? RecordedAsk { get; init; }
    internal bool HideOpenAsk { get; init; }
    internal bool AppClosed { get; init; }
    internal bool HostStillWaiting { get; init; }
    internal bool IsWaitingForApprovalCheck => Status == ConversationStatus.Waiting ||
        RecordedAsk?.Kind == AskKind.Choice || HostStillWaiting;
    internal ConversationStatus DisplayStatus => AppClosed ? ConversationStatus.Idle : Status;
    internal PendingAsk? Ask => AppClosed || HideOpenAsk && RawAsk?.Kind == AskKind.Open ? null : RawAsk;
    internal PendingAsk? RawAsk => RecordedAsk ??
        (Status == ConversationStatus.Waiting ? new("", AskKind.Approval, 0) : null);
    internal string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Loc.Get("conv.untitled") : Title;
}
public sealed record ConversationResult(ImmutableArray<Conversation> Items, bool Unavailable)
{
    internal bool MissingSource { get; init; }
    internal bool ReadFailed { get; init; }
}
public interface IConversationSource
{
    TargetApp App { get; }
    ConversationResult Read(); // called only on the background worker
}
public static class ConversationRules
{
    public static ImmutableArray<Conversation> Select(IEnumerable<Conversation> items, IReadOnlyDictionary<string, DateTimeOffset> opened, DateTimeOffset now) =>
        SelectResolved(items.Select(c => Resolve(c, opened, now)));
    internal static ImmutableArray<Conversation> SelectResolved(IEnumerable<Conversation> items) =>
        items.OrderBy(c => c.Ask is not null ? -1 : (int)c.DisplayStatus).ThenByDescending(c => c.Activity).Take(6).ToImmutableArray();
    internal static Conversation Resolve(Conversation c, IReadOnlyDictionary<string, DateTimeOffset> opened, DateTimeOffset now)
    {
        var end = c.CompletedAt;
        var ended = end is { } time && time != DateTimeOffset.MinValue && time <= now;
        var seen = ended && opened.TryGetValue(c.Key, out var visited) && visited >= end;
        if (c.RecordedAsk?.Kind == AskKind.Open)
            c = c with { HideOpenAsk = !ended || seen || now - end > TimeSpan.FromHours(24) };
        return c.Status == ConversationStatus.Completed && (!ended || seen || now - end > TimeSpan.FromMinutes(30))
            ? c with { Status = ConversationStatus.Idle } : c;
    }
    public static string Text(ConversationStatus status) => status switch
    { ConversationStatus.Waiting => Loc.Get("conv.waiting.short"), ConversationStatus.Error => Loc.Get("conv.error"), ConversationStatus.Running => Loc.Get("conv.running"), ConversationStatus.Completed => Loc.Get("conv.completed"), _ => Loc.Get("conv.idle") };
    // Longer wording for tooltips, accessibility names and the tasks window.
    public static string FullText(ConversationStatus status) => status == ConversationStatus.Waiting ? Loc.Get("conv.waiting") : Text(status);
    public static string? Link(Conversation c) => c.App switch
    {
        var app when app == TargetApp.Claude && Regex.IsMatch(c.Id, @"\Alocal_[0-9a-fA-F-]{36}\z", RegexOptions.CultureInvariant) => "claude://code/continue?session=" + c.Id,
        var app when app == TargetApp.Codex && c.Id.Length == 36 && Guid.TryParseExact(c.Id, "D", out _) => "codex://threads/" + c.Id,
        _ => null
    };
    internal static DateTimeOffset Time(string? value, bool milliseconds = false)
    {
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            try { return milliseconds || number > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds((long)number) : DateTimeOffset.FromUnixTimeSeconds((long)number); }
            catch (ArgumentOutOfRangeException) { return DateTimeOffset.MinValue; }
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.MinValue;
    }
    internal static string? String(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p)
        && p.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? p.ToString() : null;
}
internal static class LocalStamp
{
    internal static string File(string path) => Read(path, out _);
    // The stamp and the file's last write time from one lookup; "missing" when the file does not exist or is not allowed.
    internal static string Read(string path, out DateTime lastWriteUtc)
    {
        lastWriteUtc = default;
        try
        {
            var info = SafeFiles.LocalStampInfoOrNull(path);
            if (info is null || !info.Exists) return "missing";
            lastWriteUtc = info.LastWriteTimeUtc;
            return $"{lastWriteUtc.Ticks}:{info.Length}:{info.CreationTimeUtc.Ticks}";
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return "missing"; }
    }
    // The cached stamp equals the current one and the file exists: what the readers used to learn by opening the file.
    internal static bool Same(string? cached, string stamp) => stamp != "missing" && stamp == cached;
    // As Same, but a file this fresh is not trusted: a rewrite inside one timestamp tick keeps the same stamp.
    internal static bool Unchanged(string? cached, string stamp, DateTime lastWriteUtc) =>
        stamp != "missing" && stamp == cached && DateTime.UtcNow - lastWriteUtc > TimeSpan.FromMilliseconds(250);
    internal static string Opened(FileStream file) =>
        $"{System.IO.File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks}:{file.Length}:{TranscriptIdentity.From(file)}";
    internal static string Database(string path) => File(path) + ";" + File(path + "-wal");
}

internal sealed class StampedSource<T>
{
    private (string Stamp, T Value)? _previous;

    internal T Read(string stamp, Func<T> load)
    {
        if (_previous is { } previous && previous.Stamp == stamp) return previous.Value;
        var value = load();
        _previous = (stamp, value);
        return value;
    }
}
public abstract class CachedConversationSource : IConversationSource
{
    public abstract TargetApp App { get; }
    private string? _stamp;
    private ConversationResult _cached = new([], false);
    protected bool RetryRecords { get; set; }
    protected abstract string Stamp();
    protected abstract IReadOnlyList<Conversation> Load();
    public ConversationResult Read()
    {
        try
        {
            var stamp = Stamp();
            if (stamp == _stamp) return _cached;
            RetryRecords = false;
            var items = Load().OrderByDescending(c => c.Activity).Take(60).ToImmutableArray();
            _cached = new(items, false) { ReadFailed = RetryRecords && items.IsEmpty };
            _stamp = RetryRecords ? null : stamp;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { _stamp = null; _cached = new([], true) { MissingSource = true }; }
        catch (Exception e) when (WorkMonitorJson.Failure(e))
        { _stamp = null; _cached = new([], true); }
        return _cached;
    }
}
public sealed class ClaudeConversationSource(string directory, string runtimeDirectory, Func<int, bool>? processAlive = null, string? transcriptProjects = null) : CachedConversationSource
{
    public override TargetApp App => TargetApp.Claude;
    private readonly Dictionary<string, (string Stamp, JsonElement Data)> _files = new(StringComparer.OrdinalIgnoreCase);
    private string[] _metadata = [], _runtime = [];
    private readonly AskTranscripts _asks = new(transcriptProjects, TargetApp.Claude);
    protected override string Stamp()
    {
        // *.key is never enumerated or opened.
        _metadata = ClaudeFiles.List(SafeFiles.RequireLocalDirectory(directory)).ToArray();
        _runtime = SafeFiles.FinalDirectory(runtimeDirectory) is { } runtime ? Directory.GetFiles(runtime, "*.json") : [];
        return string.Join("|", _metadata.Concat(_runtime).Order(StringComparer.OrdinalIgnoreCase).Select(p => p + LocalStamp.File(p))) +
            _asks.Stamp() + string.Join(",", _runtime.Select(p => _files.TryGetValue(p, out var f) && int.TryParse(ConversationRules.String(f.Data, "pid"), out var pid) ? Alive(pid) : false));
    }
    private bool Alive(int pid)
    {
        if (processAlive is not null) return processAlive(pid);
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
    private JsonElement ReadJson(string path, bool runtime)
    {
        _files.TryGetValue(path, out var cached);
        try
        {
            var stamp = LocalStamp.File(path);
            if (cached.Stamp == stamp) return cached.Data;
            var data = ReadMetadata(path, "sessionId", "cliSessionId", "title", "isArchived", "lastActivityAt", "lastTurnEdgeAt",
                "turnOpenAt", "latestUserFrameAt", "hostSessionId", "pid", "status", "statusUpdatedAt", "cwd", "workingDirectory");
            if (runtime ? !int.TryParse(ConversationRules.String(data, "pid"), out _) : !ClaudeFiles.HasSessionId(data))
                throw new JsonException();
            _files[path] = (stamp, data);
            return data;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e))
        {
            RetryRecords = true;
            return cached.Data;
        }
    }
    internal static JsonElement ReadMetadata(string path, params string[] fields)
    {
        using var stream = SafeFiles.OpenLocal(path, ".json");
        if (stream.Length > 2 * 1024 * 1024) throw new IOException("元数据过大");
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        var metadata = new Dictionary<string, JsonElement>();
        foreach (var name in fields)
        {
            if (doc.RootElement.TryGetProperty(name, out var value) &&
                value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                // Decode here so an invalid escape never poisons subsequent reads of the cache.
                _ = value.ToString();
                metadata[name] = value;
            }
        }
        return JsonSerializer.SerializeToElement(metadata);
    }
    protected override IReadOnlyList<Conversation> Load()
    {
        var live = _runtime.Select(p => ReadJson(p, true)).Where(r => int.TryParse(ConversationRules.String(r, "pid"), out var pid) && Alive(pid)).ToArray();
        var result = new List<Conversation>();
        var sessions = new Dictionary<string, string?>();
        foreach (var path in _metadata)
        {
            var m = ReadJson(path, false);
            if (ConversationRules.String(m, "isArchived") is "True" or "true" or "1") continue;
            var id = ConversationRules.String(m, "sessionId");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var cli = ConversationRules.String(m, "cliSessionId");
            if (!sessions.TryAdd(id, cli)) sessions[id] = null;
            var runtime = live.Where(r => (!string.IsNullOrEmpty(cli) && ConversationRules.String(r, "sessionId") == cli) || ConversationRules.String(r, "hostSessionId") == id)
                .OrderByDescending(r => ConversationRules.Time(ConversationRules.String(r, "statusUpdatedAt"))).FirstOrDefault();
            var state = runtime.ValueKind == JsonValueKind.Object ? ConversationRules.String(runtime, "status") : null;
            var status = state == "busy" ? ConversationStatus.Running : state?.Contains("waiting", StringComparison.OrdinalIgnoreCase) == true ? ConversationStatus.Waiting : ConversationStatus.Idle;
            var edge = ConversationRules.Time(ConversationRules.String(m, "lastTurnEdgeAt"));
            // A message can be written down before its turn opens; the end of the turn before it says nothing about it.
            var start = new[] { "turnOpenAt", "latestUserFrameAt" }.Max(name => ConversationRules.Time(ConversationRules.String(m, name)));
            // The app keeps the process alive after a turn: "idle" is as finished as a process that has gone.
            // An unknown live runtime status stays idle; never infer that it completed.
            if (state is null or "idle" && edge > DateTimeOffset.MinValue && edge >= start) status = ConversationStatus.Completed;
            result.Add(new(App, id, ConversationRules.String(m, "title") ?? "", status,
                ConversationRules.Time(ConversationRules.String(m, "lastActivityAt")), status == ConversationStatus.Completed ? edge : null, ClaudeProjects.ProjectPath(ConversationRules.String(m, "cwd") ?? ConversationRules.String(m, "workingDirectory"))));
        }
        foreach (var old in _files.Keys.Except(_metadata.Concat(_runtime), StringComparer.OrdinalIgnoreCase).ToArray()) _files.Remove(old);
        return _asks.Attach(result, sessions);
    }
}
public sealed class NimbalystConversationSource(string database, string? transcriptProjects = null) : CachedConversationSource
{
    public override TargetApp App => TargetApp.Nimbalyst;
    private readonly AskTranscripts _asks = new(transcriptProjects, TargetApp.Nimbalyst);
    protected override string Stamp() => LocalStamp.Database(database) + _asks.Stamp();
    protected override IReadOnlyList<Conversation> Load()
    {
        using var db = new LocalSqlite(database);
        var columns = db.Query("PRAGMA table_info(ai_sessions)").Select(r => r["name"]).ToHashSet();
        var workspace = columns.Contains("workspace_id") ? "workspace_id" : "NULL";
        var provider = columns.Contains("provider") && columns.Contains("provider_session_id")
            ? "CASE WHEN lower(provider) IN ('claude','anthropic','claude-code') THEN provider_session_id ELSE NULL END" : "NULL";
        var rows = db.Query($"SELECT id,title,status,last_activity,{workspace} AS workspace_id,{provider} AS provider_id FROM ai_sessions WHERE is_archived = ? AND id IS NOT NULL AND trim(id) <> ''", 0);
        var result = rows.Select(r =>
        {
            var time = ConversationRules.Time(r["last_activity"]);
            var status = r["status"] switch { "running" => ConversationStatus.Running, "waiting_for_input" => ConversationStatus.Waiting, "error" => ConversationStatus.Error, "completed" => ConversationStatus.Completed, _ => ConversationStatus.Idle };
            return new Conversation(App, r["id"]!, r["title"] ?? "", status, time, status == ConversationStatus.Completed ? time : null, r["workspace_id"]);
        }).ToArray();
        return _asks.Attach(result, rows.GroupBy(r => r["id"]!).ToDictionary(g => g.Key,
            g => g.Count() == 1 ? g.First()["provider_id"] : null));
    }
}
public sealed class CodexConversationSource(string database) : CachedConversationSource
{
    public override TargetApp App => TargetApp.Codex;
    private readonly RolloutStatusReader _reader = new();
    private string[] _rollouts = [];
    private readonly StampedSource<List<Dictionary<string, string?>>> _rows = new();
    private readonly Dictionary<string, (string Path, ConversationStatus Status, DateTimeOffset? End)> _lastStatus = new();
    protected override string Stamp() => LocalStamp.Database(database) + string.Join("|", _rollouts.Select(p => p + LocalStamp.File(p)));
    private List<Dictionary<string, string?>> ReadThreads()
    {
        using var db = new LocalSqlite(database);
        var columns = db.Query("PRAGMA table_info(threads)").Select(r => r["name"]).ToHashSet();
        var title = columns.Contains("name") ? "COALESCE(NULLIF(title,''),name)" : "title";
        var source = columns.Contains("thread_source") ? "COALESCE(source,thread_source,'')" : "COALESCE(source,'')";
        var project = columns.Contains("project_id") ? "project_id" : "NULL";
        return db.Query($"SELECT id,{title} AS title,rollout_path,recency_at_ms,{project} AS project_id FROM threads WHERE archived = ? AND id IS NOT NULL AND trim(id) <> '' AND lower({source}) NOT LIKE ? AND lower({source}) <> ? ORDER BY recency_at_ms DESC LIMIT 60", 0, "%subagent%", "exec");
    }
    protected override IReadOnlyList<Conversation> Load()
    {
        var rows = _rows.Read(LocalStamp.Database(database), ReadThreads);
        _rollouts = rows.Take(12).Select(r => r["rollout_path"]).OfType<string>().Where(p => p.Length > 0).ToArray();
        _reader.Retain(_rollouts);
        var seen = new HashSet<string>();
        var result = rows.Select((r, index) =>
        {
            var id = r["id"]!;
            var path = r["rollout_path"] ?? "";
            var lifecycle = (Status: ConversationStatus.Idle, CompletedAt: (DateTimeOffset?)null);
            PendingAsk? pending = null;
            if (index < 12)
            {
                seen.Add(id);
                try
                {
                    lifecycle = _reader.Read(path);
                    pending = _reader.Pending(path, lifecycle.Status);
                    _lastStatus[id] = (path, lifecycle.Status, lifecycle.CompletedAt);
                }
                catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException)
                {
                    RetryRecords = true;
                    if (_lastStatus.TryGetValue(id, out var old) && old.Path == path) lifecycle = (old.Status, old.End);
                }
            }
            return new Conversation(App, id, r["title"] ?? "", lifecycle.Status,
                ConversationRules.Time(r["recency_at_ms"], true), lifecycle.CompletedAt, r["project_id"]) { RecordedAsk = pending };
        }).ToArray();
        foreach (var id in _lastStatus.Keys.Where(id => !seen.Contains(id)).ToArray()) _lastStatus.Remove(id);
        return result;
    }
}

internal static class ClaudeFiles
{
    internal static IEnumerable<string> List(string directory)
    {
        // Ignore inaccessible subtrees, but allow access errors opening the source root to surface.
        foreach (var file in Directory.EnumerateFiles(directory, "local_*.json")) yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
            string[] files;
            try
            {
                files = Directory.GetFiles(child, "local_*.json", new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { continue; }
            foreach (var file in files) yield return file;
        }
    }

    internal static bool HasSessionId(JsonElement data) => data.TryGetProperty("sessionId", out var id)
        && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString());
}
