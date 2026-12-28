using System.Text;
using System.Text.Json;

namespace AiKeypad;

internal sealed record WorkMonitorPaths(string CodexDatabase, string ClaudeMetadata, string ClaudeRuntime,
    string ClaudeProjects, string NimDatabase, string Routing)
{
    internal string? DispatchCache { get; init; }
    internal string? TraceCache { get; init; }
    internal WorkMonitorPaths ForInstalled(Func<TargetApp, bool> includes) => this with
    {
        CodexDatabase = includes(TargetApp.Codex) ? CodexDatabase : "",
        ClaudeMetadata = includes(TargetApp.Claude) ? ClaudeMetadata : "",
        ClaudeRuntime = includes(TargetApp.Claude) ? ClaudeRuntime : "",
        ClaudeProjects = includes(TargetApp.Claude) ? ClaudeProjects : "",
        NimDatabase = includes(TargetApp.Nimbalyst) ? NimDatabase : "",
        Routing = AppCatalog.BuiltIns.Any(a => a.Has(AppCapability.Dispatch) && includes(a.Id)) ? Routing : ""
    };
    internal static WorkMonitorPaths Default => ForRouting(SettingsStore.Default.Load().RoutingLogPath);
    internal static WorkMonitorPaths ForRouting(string routing)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var app = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return new(Path.Combine(home, ".codex", "state_5.sqlite"), Path.Combine(app, "Claude", "claude-code-sessions"),
            Path.Combine(home, ".claude", "sessions"), Path.Combine(home, ".claude", "projects"),
            Path.Combine(app, "@nimbalyst", "electron", "sqlite-db", "nimbalyst.sqlite"),
            routing) { DispatchCache = Path.Combine(AppPaths.Root, "dispatch-cache.json"), TraceCache = Path.Combine(AppPaths.Root, "trace-checkpoints.json") };
    }
}

internal static class WorkMonitorCache
{
    internal static T? Load<T>(string? path, Func<Stream, T?> read) where T : class
    {
        if (path is null) return null;
        try
        {
            using var stream = TranscriptLines.Open(path);
            if (stream.Length <= 16 * 1024 * 1024 && read(stream) is { } current) return current;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        try { File.Delete(path); }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        return null;
    }
}

internal sealed record WorkMonitorStep(string Content, string Status);
internal sealed record WorkMonitorTask(string Key, string Host, string Id, string Title, string Project,
    string ParentId, string Executor, string Model, string Status, string Evidence, string Turn,
    DateTimeOffset Activity, IReadOnlyList<WorkMonitorStep> Plan, string ProviderSessionId = "")
{
    public string ParentName { get; init; } = "";
    public IReadOnlyList<DispatchEvidence> Dispatches { get; init; } = [];
    public DateTimeOffset? SessionStartedAt { get; init; }
    public string TaskId { get; init; } = "";
    public string ModelId { get; init; } = "";
    public bool ModelObserved { get; init; }
    // The rollout never stated a model; the threads table did. Shown by name, but not treated as an observed turn model.
    public bool ModelFromThread { get; init; }
    public string Effort { get; init; } = "";
    public string Source { get; init; } = "";
    public string Role { get; init; } = "";
    public string Description { get; init; } = "";
    public string TaskTitle { get; init; } = "";
    public string ProjectPath { get; init; } = "";
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
}
internal static class WorkMonitorView
{
    internal static bool Active(WorkMonitorTask t) => t.Status is WorkStatus.Running or WorkStatus.Pending;
    internal static IReadOnlyList<WorkMonitorTask> Select(IReadOnlyList<WorkMonitorTask> all, int mode, DateTimeOffset now) => all
        .Where(t => mode == 2 || Active(t) || (mode == 1 ? now - t.Activity < TimeSpan.FromDays(7) :
            t.ParentId.Length > 0 && now - t.Activity < TimeSpan.FromMinutes(30) &&
            (WorkStatus.IsEnded(t.Status) || WorkStatus.IsError(t.Status))))
        .OrderBy(t => Active(t) ? 0 : 1).ThenByDescending(t => t.Activity).ToArray();
}
internal sealed record WorkMonitorRoute(string Key, string Project, string Task, string Phase, string Kind,
    string Executor, string Model, string Effort, string State, string Evidence, DateTimeOffset Time)
{
    public string ManagerId { get; init; } = "";
    public string ManagerModel { get; init; } = "";
}
internal sealed record WorkMonitorSnapshot(IReadOnlyList<WorkMonitorTask> Tasks, IReadOnlyList<WorkMonitorRoute> Routes,
    IReadOnlyList<string> Notices, DateTimeOffset Time)
{
    internal bool Details { get; init; } = true;
}

// The panel and work window share one collector and one refresh lifetime.
internal sealed class WorkMonitorService : IAsyncDisposable
{
    private readonly WorkMonitorCollector _collector;
    private readonly WorkMonitorPaths _paths;
    private readonly TimeSpan _interval;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly TimeSpan _changeDelay;
    private CancellationTokenSource? _visible;
    private Task _loop = Task.CompletedTask;
    private readonly object _sync = new();
    private bool _disposed;
    private volatile bool _details;
    private readonly bool _progressOnly;
    private readonly Func<TargetApp, bool>? _includesApp;
    private WorkMonitorSnapshot? _published;
    internal WorkMonitorService(WorkMonitorPaths paths, TimeSpan? interval = null, Func<int, bool>? alive = null,
        ReadMetrics? metrics = null, TimeSpan? changeDelay = null, bool progressOnly = false,
        Func<TargetApp, bool>? includesApp = null)
    {
        _progressOnly = progressOnly;
        _details = !progressOnly;
        _paths = progressOnly ? paths with
        {
            Routing = "", DispatchCache = null,
            TraceCache = paths.TraceCache is { } trace ? Path.ChangeExtension(trace, ".progress.json") : null
        } : paths;
        _includesApp = includesApp;
        _collector = new(_paths, alive, metrics, progressOnly, includesApp);
        _collector.InitializeCaches();
        _interval = interval ?? TimeSpan.FromSeconds(15); _changeDelay = changeDelay ?? TimeSpan.FromMilliseconds(600);
    }
    internal event Action<WorkMonitorSnapshot>? Changed;
    internal bool IsPolling { get { lock (_sync) return _visible is not null; } }
    internal void SetVisible(bool visible)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (visible == (_visible is not null)) return;
            if (!visible) { _visible!.Cancel(); _visible = null; return; }
            var cancel = _visible = new(); var previous = _loop;
            _loop = Task.Run(async () =>
            {
                WorkChangeSignal? watch = null;
                WorkMonitorPaths? watchedPaths = null;
                try
                {
                    await previous.ConfigureAwait(false);
                    while (!cancel.IsCancellationRequested)
                    {
                        var paths = _includesApp is null ? _paths : _paths.ForInstalled(_includesApp);
                        if (watchedPaths != paths)
                        {
                            watch?.Dispose();
                            watch = new(paths, Pulse);
                            watchedPaths = paths;
                        }
                        await BackgroundPoll.Run(() => RefreshAsync(cancel.Token, _details), cancel.Token).ConfigureAwait(false);
                        if (await _signal.WaitAsync(_interval, cancel.Token).ConfigureAwait(false))
                        {
                            await Task.Delay(_changeDelay, cancel.Token).ConfigureAwait(false);
                            _signal.Wait(0);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                finally { watch?.Dispose(); cancel.Dispose(); }
            });
        }
    }
    private void Pulse()
    {
        lock (_sync)
            if (!_disposed && _signal.CurrentCount == 0) _signal.Release();
    }
    internal void ApplicationsChanged() { if (IsPolling) Pulse(); }
    internal void SetDetails(bool details)
    {
        if (_details == details) return;
        _details = details;
        if (IsPolling) Pulse();
    }
    internal async Task<WorkMonitorSnapshot> RefreshAsync(CancellationToken token = default, bool details = true)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var snapshot = await Task.Run(() => _collector.Read(token, details && !_progressOnly), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (_published is null || !Equivalent(_published, snapshot))
            {
                _published = snapshot;
                Changed?.Invoke(snapshot);
            }
            return snapshot;
        }
        finally { _gate.Release(); }
    }
    private static bool Equivalent(WorkMonitorSnapshot old, WorkMonitorSnapshot next)
    {
        if (old.Details != next.Details) return false;
        if (!next.Details)
            return SameTasks(old.Tasks.Where(t => t.Plan.Count > 0), next.Tasks.Where(t => t.Plan.Count > 0),
                (a, b) => a.Key == b.Key && a.Plan.SequenceEqual(b.Plan));
        return old.Time.ToUnixTimeSeconds() / 60 == next.Time.ToUnixTimeSeconds() / 60 &&
            old.Routes.SequenceEqual(next.Routes) && old.Notices.SequenceEqual(next.Notices)
            && SameTasks(old.Tasks, next.Tasks, (a, b) => a with { Plan = [], Dispatches = [] } == b with { Plan = [], Dispatches = [] }
                && a.Plan.SequenceEqual(b.Plan) && a.Dispatches.SequenceEqual(b.Dispatches));
    }
    private static bool SameTasks(IEnumerable<WorkMonitorTask> left, IEnumerable<WorkMonitorTask> right,
        Func<WorkMonitorTask, WorkMonitorTask, bool> equals)
    {
        using var a = left.GetEnumerator();
        using var b = right.GetEnumerator();
        while (a.MoveNext())
            if (!b.MoveNext() || !equals(a.Current, b.Current)) return false;
        return !b.MoveNext();
    }
    public async ValueTask DisposeAsync()
    {
        Task loop;
        lock (_sync) { if (_disposed) return; _disposed = true; _visible?.Cancel(); _visible = null; loop = _loop; }
        await loop.ConfigureAwait(false);
        // A window may have asked for a read of its own: it ends before the caches are written, and none starts after.
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _collector.Flush(); } finally { _gate.Release(); }
        _signal.Dispose();
    }
}

internal static class WorkMonitorJson
{
    internal const int MaxBytes = 2 * 1024 * 1024, MaxLines = 6000, MaxLineBytes = 256 * 1024, MaxSessions = 120;
    internal static string S(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ? p.ToString() : "";
    internal static JsonElement P(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) ? p : default;
    internal static IEnumerable<JsonElement> Array(JsonElement e) => e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];
    internal static string Safe(string? text, int length = 320) => string.IsNullOrWhiteSpace(text) ? WorkStatus.UnknownValue : new string(text.Where(c => !char.IsControl(c) || c == '\n').Take(length).ToArray());
    internal static bool Failure(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentException or System.Security.SecurityException;
    internal static JsonDocument Metadata(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > MaxBytes) throw new IOException();
        return JsonDocument.Parse(file);
    }
    internal static JsonDocument Metadata(FileStream file)
    {
        if (file.Length > MaxBytes) throw new IOException();
        return JsonDocument.Parse(file);
    }
    // Fixed byte snapshot, complete newline records only. A partial final line never discards its predecessor.
    internal static List<JsonElement> Tail(string path, Func<JsonElement, JsonElement?> project, out bool limited, out int damaged, CancellationToken token = default)
    {
        using var file = SafeFiles.OpenLocal(path, ".jsonl");
        return Tail(file, project, out limited, out damaged, token);
    }
    internal static List<JsonElement> Tail(FileStream file, Func<JsonElement, JsonElement?> project, out bool limited, out int damaged, CancellationToken token = default)
    {
        var length = file.Length; var offset = Math.Max(0, length - MaxBytes); limited = offset > 0; damaged = 0;
        file.Position = offset;
        var bytes = new byte[(int)(length - offset)]; var read = 0;
        while (read < bytes.Length) { token.ThrowIfCancellationRequested(); var n = file.Read(bytes, read, bytes.Length - read); if (n == 0) break; read += n; }
        var ranges = new Queue<(int Start, int Length)>(); var start = 0; var discard = offset > 0;
        for (var i = 0; i < read; i++)
        {
            if (bytes[i] != '\n') continue;
            token.ThrowIfCancellationRequested();
            if (!discard && i - start > 0)
            {
                ranges.Enqueue((start, i - start));
                if (ranges.Count > MaxLines) { ranges.Dequeue(); limited = true; }
            }
            discard = false; start = i + 1;
        }
        var records = new List<JsonElement>();
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            if (range.Length > MaxLineBytes) { limited = true; damaged++; records.Add(JsonSerializer.SerializeToElement(new { type = "work_monitor_gap" })); continue; }
            try
            {
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bytes, range.Start, range.Length).TrimStart('\uFEFF'));
                if (project(doc.RootElement) is { } selected) records.Add(selected);
            }
            catch (Exception e) when (Failure(e)) { damaged++; records.Add(JsonSerializer.SerializeToElement(new { type = "work_monitor_gap" })); }
        }
        return records;
    }
    internal static IReadOnlyList<WorkMonitorStep> Steps(JsonElement array, string content) => Array(array)
        .Where(p => !string.IsNullOrWhiteSpace(S(p, content))).Take(100)
        .Select(p => new WorkMonitorStep(Safe(S(p, content), 2000), Safe(S(p, "status"), 60))).ToArray();
}
