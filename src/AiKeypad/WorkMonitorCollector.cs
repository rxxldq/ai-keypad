using System.Diagnostics;
using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

internal sealed class WorkMonitorCollector(WorkMonitorPaths paths, Func<int, bool>? processAlive = null,
    ReadMetrics? metrics = null, bool progressOnly = false, Func<TargetApp, bool>? includesApp = null)
{
    private readonly List<string> _notices = [];
    private readonly DispatchScanner? _dispatches = progressOnly ? null : new(paths.DispatchCache);
    internal long DispatchBytesRead => _dispatches?.BytesRead ?? 0;
    private readonly Dictionary<string, (string Stamp, WorkTranscript Source, WorkMonitorTrace Trace)> _traceCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Stamp, JsonElement Data)> _metadataCache = new(StringComparer.OrdinalIgnoreCase);
    private (string Stamp, IReadOnlyList<WorkMonitorRoute> Routes, bool Limited, int Damaged)? _routes;
    private string[]? _projects;
    private sealed record Rows(List<Dictionary<string, string?>> Data, List<Dictionary<string, string?>> Edges, string[] Notices);
    private readonly StampedSource<Rows> _codexRows = new();
    private readonly StampedSource<Rows> _nimRows = new();
    internal long TranscriptBytesRead { get; private set; }
    private readonly TraceCheckpoints _checkpoints = new(paths.TraceCache);
    internal void InitializeCaches() { _dispatches?.InitializeCache(); _checkpoints.InitializeCache(); }
    internal void Flush() { _dispatches?.Save(); _checkpoints.Save(true); }
    internal int TraceReads { get; private set; }
    internal int MetadataReads { get; private set; }
    private JsonElement Metadata(string path, bool runtime, params string[] fields)
    {
        _metadataCache.TryGetValue(path, out var cached);
        try
        {
            var stamp = LocalStamp.Read(path, out var written);
            // A file rewritten inside one timestamp tick keeps its stamp; do not trust the stamp for a file this fresh.
            if (LocalStamp.Unchanged(cached.Stamp, stamp, written)) return cached.Data;
            var data = ClaudeConversationSource.ReadMetadata(path, fields);
            if (runtime ? !int.TryParse(S(data, "pid"), out _) : !ClaudeFiles.HasSessionId(data)) throw new JsonException();
            if (_metadataCache.Count >= 512) _metadataCache.Clear();
            _metadataCache[path] = (stamp, data); MetadataReads++;
            return data;
        }
        catch (Exception e) when (cached.Data.ValueKind == JsonValueKind.Object && Failure(e)) { return cached.Data; }
    }
    private IReadOnlyList<WorkMonitorRoute> Routes(CancellationToken token)
    {
        // The stamp is taken before opening: a write between the stamp and the read is picked up on the next round.
        var stamp = LocalStamp.File(paths.Routing);
        if (_routes is not { } cached || !LocalStamp.Same(cached.Stamp, stamp))
        {
            using var file = SafeFiles.OpenLocal(paths.Routing, ".jsonl");
            var routes = WorkMonitorParsing.Routes(file, out var limit, out var bad, token);
            _routes = cached = (stamp, routes, limit, bad);
        }
        Quality("路由", cached.Limited, cached.Damaged); return cached.Routes;
    }
    private WorkMonitorTrace Trace(string path, bool codex, CancellationToken token, bool active = false, bool evidence = false)
    {
        token.ThrowIfCancellationRequested();
        var stamp = LocalStamp.File(path); var key = (codex ? "codex:" : "claude:") + path;
        if (!_traceCache.TryGetValue(key, out var cached) || !LocalStamp.Same(cached.Stamp, stamp))
        {
            using var file = SafeFiles.OpenLocal(path, ".jsonl");
            var source = cached.Source ?? new WorkTranscript(codex, progressOnly);
            var previousBytes = source.BytesRead;
            // A live or recent session is folded once from its first byte; the facts it states once live far before the tail.
            var full = source.Full || active || File.GetLastWriteTimeUtc(file.SafeFileHandle) > DateTime.UtcNow.AddMinutes(-30);
            var shared = evidence && !codex ? _dispatches?.Begin(path) : null;
            var trace = source.Read(path, full, _checkpoints, shared, DateTimeOffset.UtcNow, token, file);
            TranscriptBytesRead += source.BytesRead - previousBytes;
            if (_traceCache.Count >= 384) _traceCache.Clear();
            _traceCache[key] = cached = (stamp, source, trace); TraceReads++;
        }
        return cached.Trace.Status == WorkStatus.Running && DateTimeOffset.UtcNow - cached.Trace.Activity > TimeSpan.FromMinutes(10)
            ? cached.Trace with { Status = WorkStatus.StaleRunning } : cached.Trace;
    }
    private string? ClaudePath(string cli)
    {
        if (includesApp?.Invoke(TargetApp.Claude) == false || !Guid.TryParse(cli, out _)) return null;
        _projects ??= SafeFiles.FinalDirectory(paths.ClaudeProjects) is { } local
            ? Directory.EnumerateDirectories(local).Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0).Take(401).ToArray() : [];
        var matches = _projects.Take(400).Select(d => Path.Combine(d, cli + ".jsonl")).Where(p => LocalStamp.File(p) != "missing").Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
    private static string Title(string title) => WorkDivision.OneLine(title);
    internal WorkMonitorSnapshot Read(CancellationToken token = default, bool details = true)
    {
        _notices.Clear(); _projects = null; var tasks = new List<WorkMonitorTask>(); IReadOnlyList<WorkMonitorRoute> routes = [];
        foreach (var source in new (TargetApp App, Action Read)[] {
            (TargetApp.Codex, () => ReadCodex(tasks, token, details)), (TargetApp.Claude, () => ReadClaude(tasks, token, details)),
            (TargetApp.Nimbalyst, () => ReadNim(tasks, token, details)) })
        {
            token.ThrowIfCancellationRequested();
            if (includesApp?.Invoke(source.App) == false) continue;
            using var timing = metrics?.Track("work." + source.App);
            try { source.Read(); }
            catch (Exception e) when (Failure(e)) { _notices.Add(source.App + "：来源不可用或格式不兼容（其他来源继续）"); }
        }
        if (details)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(paths.Routing) &&
                (includesApp is null || AppCatalog.BuiltIns.Any(app => app.Has(AppCapability.Dispatch) && includesApp(app.Id))))
            {
                using var timing = metrics?.Track("work.路由");
                try { routes = Routes(token); }
                catch (Exception e) when (Failure(e)) { _notices.Add("路由：来源不可用或格式不兼容（其他来源继续）"); }
            }
            _dispatches?.Save();
        }
        _checkpoints.Save(false);
        // Host+stable id only. Never merge by title, time or model alias.
        var unique = tasks.GroupBy(t => t.Key).Select(g => g.OrderByDescending(t => t.Activity).First()).ToArray();
        return new(unique.Select(t => t with { ParentName = unique.FirstOrDefault(p => p.Host == t.Host && p.Id == t.ParentId)?.Title ?? "" })
            .OrderBy(t => t.Status == WorkStatus.Running ? 0 : WorkStatus.IsPendingFamily(t.Status) ? 1 : 2).ThenByDescending(t => t.Activity).ToArray(), routes, _notices.ToArray(), DateTimeOffset.Now) { Details = details };
    }
    private void Quality(string name, bool limited, int bad)
    {
        if (limited) _notices.Add(name + "：达到扫描上限，较早状态/关系/Plan 可能未覆盖");
        if (bad > 0) _notices.Add(name + $"：{bad} 条记录损坏/过大，已单独跳过");
    }
    private static string Value(Dictionary<string, string?> r, string key) => r.GetValueOrDefault(key) ?? "";
    private string Columns(LocalSqlite db, string table, string[] desired)
    {
        var columns = db.Query($"PRAGMA table_info({table})").Select(r => r["name"]).ToHashSet();
        if (!columns.Contains("id")) throw new IOException();
        var missing = desired.Where(c => !columns.Contains(c)).ToArray();
        if (missing.Length > 0) _notices.Add(table + "：缺列 " + string.Join(", ", missing));
        return string.Join(",", desired.Select(c => columns.Contains(c) ? c : $"NULL AS {c}"));
    }
    private Rows ReadCodexRows()
    {
        var noticeStart = _notices.Count;
        using var db = new LocalSqlite(paths.CodexDatabase);
        var columns = Columns(db, "threads", ["id", "title", "name", "cwd", "model", "reasoning_effort", "source", "rollout_path", "recency_at_ms"]);
        var rows = db.Query($"SELECT {columns} FROM threads ORDER BY recency_at_ms DESC LIMIT {MaxSessions + 1}");
        Quality("Codex 会话", rows.Count > MaxSessions, 0);
        List<Dictionary<string, string?>> edges = [];
        if (!progressOnly)
        {
            try { edges = db.Query("SELECT parent_thread_id,child_thread_id,status FROM thread_spawn_edges LIMIT 2001"); Quality("Codex 父子边", edges.Count > 2000, 0); }
            catch (Exception e) when (Failure(e)) { _notices.Add("Codex：父子边不可用，任务仍显示"); }
        }
        var notices = _notices.Skip(noticeStart).ToArray();
        _notices.RemoveRange(noticeStart, notices.Length);
        return new(rows, edges, notices);
    }
    private void ReadCodex(List<WorkMonitorTask> all, CancellationToken token, bool details)
    {
        var (rows, edges, notices) = _codexRows.Read(LocalStamp.Database(paths.CodexDatabase), ReadCodexRows);
        _notices.AddRange(notices);
        var traces = new Dictionary<string, WorkMonitorTrace>();
        foreach (var r in rows.Take(MaxSessions))
        {
            token.ThrowIfCancellationRequested(); var id = Value(r, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            try { traces[id] = Trace(Value(r, "rollout_path"), true, token); Quality("Codex " + id, traces[id].Limited, traces[id].Damaged); }
            catch (Exception e) when (Failure(e)) { _notices.Add("Codex " + id + "：rollout 不可用，活动/Plan 未证实"); }
        }
        foreach (var r in rows.Take(MaxSessions))
        {
            var id = Value(r, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            traces.TryGetValue(id, out var t);
            var parentEdges = !details ? [] : edges.Where(e => Value(e, "child_thread_id") == id).GroupBy(e => Value(e, "parent_thread_id")).Select(g => g.First()).ToArray();
            var parent = parentEdges.Length == 1 ? Value(parentEdges[0], "parent_thread_id") : "";
            var assignments = parent.Length > 0 && traces.TryGetValue(parent, out var pt) ? pt.Spawns.Where(s => s.Child == id).ToArray() : [];
            var spawn = assignments.Length == 1 ? assignments[0] : null;
            var title = spawn is not null && spawn.Name != WorkStatus.UnknownValue ? spawn.Name : Value(r, "title");
            if (string.IsNullOrWhiteSpace(title)) title = Value(r, "name");
            var actual = t?.Model; var model = !string.IsNullOrEmpty(actual) ? actual + "（实际 turn_context）" : ConfigModel(Value(r, "model"));
            var evidence = "rollout 生命周期；source=" + Safe(Value(r, "source"));
            if (parentEdges.Length > 0) evidence += parentEdges.Length == 1 ? "；分工边 " + Safe(Value(parentEdges[0], "status")) + "（不代表运行）" : "；父关系冲突，未关联";
            if (spawn is not null) evidence += "；已配对 call_id 的分工：" + spawn.Description;
            else if (parent.Length > 0) evidence += "；具体派发调用未证实，使用线程标题";
            all.Add(new("Codex:" + id, "Codex", id, Title(title), Safe(Value(r, "cwd")), parent, Safe(Value(r, "name")) + " / Codex",
                Safe(model, 240) + " / effort " + Safe(t?.Effort is { Length: > 0 } ? t.Effort : Value(r, "reasoning_effort")), t?.Status ?? WorkStatus.Unknown, evidence,
                t?.Turn ?? "", t?.Activity > DateTimeOffset.MinValue ? t.Activity : ConversationRules.Time(Value(r, "recency_at_ms"), true), t?.Plan ?? [], id)
            { ModelId = t?.Model is { Length: > 0 } ? t.Model : Value(r, "model"), ModelObserved = !string.IsNullOrEmpty(t?.Model), ModelFromThread = string.IsNullOrEmpty(t?.Model) && Value(r, "model").Length > 0,
                Effort = t?.Effort is { Length: > 0 } ? t.Effort : Value(r, "reasoning_effort"), Source = Value(r, "source"), Description = spawn?.Description ?? "",
                StartedAt = t?.StartedAt, EndedAt = t?.EndedAt, SessionStartedAt = t?.SessionStartedAt, TaskId = t?.TaskId ?? "",
                ProjectPath = Value(r, "cwd"), TaskTitle = spawn?.Name is { Length: > 0 } name && name != WorkStatus.UnknownValue ? name : t?.What ?? "" });
        }
    }
    private static string ConfigModel(string configured) => string.IsNullOrWhiteSpace(configured) ? "未知（无实际模型证据）" : Safe(configured) + "（配置，实际未知）";
    private bool Alive(int pid)
    {
        if (processAlive is not null) return processAlive(pid);
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
    private IEnumerable<string> JsonFiles(string directory, bool recursive = false)
    {
        if (SafeFiles.FinalDirectory(directory) is not { } local) { _notices.Add(directory + "：来源目录不可用"); return []; }
        // Explicit *.json only, never enumerate keys or other file types.
        try
        {
            var files = (recursive ? ClaudeFiles.List(local) : Directory.EnumerateFiles(local, "*.json"))
                .Select(p => (Path: p, Stamp: LocalStamp.File(p))).Where(f => f.Stamp != "missing")
                .OrderByDescending(f => f.Stamp, StringComparer.Ordinal).Take(MaxSessions + 1).ToArray();
            Quality("Claude 元数据", files.Length > MaxSessions, 0);
            return files.Take(MaxSessions).Select(f => f.Path).ToArray();
        }
        catch (Exception e) when (Failure(e)) { _notices.Add(directory + "：元数据枚举不可用，其他部分继续"); return []; }
    }
    private void ReadClaude(List<WorkMonitorTask> all, CancellationToken token, bool details)
    {
        var live = new List<JsonElement>();
        foreach (var path in JsonFiles(paths.ClaudeRuntime))
        {
            try
            {
                var r = Metadata(path, true, "sessionId", "hostSessionId", "pid", "status", "statusUpdatedAt", "cwd", "name");
                if (int.TryParse(S(r, "pid"), out var pid) && Alive(pid)) live.Add(r);
            }
            catch (Exception e) when (Failure(e)) { _notices.Add("Claude：一份运行元数据不可读，其他会话继续"); }
        }
        try { _ = ClaudePath(Guid.Empty.ToString()); }
        catch (Exception e) when (Failure(e)) { _notices.Add("Claude：transcript 项目目录不可用，正式任务仍显示"); }
        Quality("Claude 项目定位", _projects?.Length > 400, 0);
        foreach (var path in JsonFiles(paths.ClaudeMetadata, true))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var m = Metadata(path, false, "sessionId", "cliSessionId", "title", "cwd", "model", "isArchived", "lastActivityAt", "lastTurnEdgeAt", "turnOpenAt", "latestUserFrameAt", "latestUserFrameId", "turnId");
                if (S(m, "isArchived") is "True" or "true" or "1") continue;
                var id = S(m, "sessionId"); var cli = S(m, "cliSessionId");
                if (id.Length == 0) { _notices.Add("Claude：元数据缺 sessionId"); continue; }
                var runtime = live.Where(r => (cli.Length > 0 && S(r, "sessionId") == cli) || S(r, "hostSessionId") == id)
                    .OrderByDescending(r => ConversationRules.Time(S(r, "statusUpdatedAt"))).FirstOrDefault();
                var state = S(runtime, "status"); var edge = ConversationRules.Time(S(m, "lastTurnEdgeAt"));
                var userFrame = ConversationRules.Time(S(m, "latestUserFrameAt"));
                var start = new[] { ConversationRules.Time(S(m, "turnOpenAt")), userFrame }.Max();
                var status = state == "busy" ? WorkStatus.Running : state.Contains("waiting", StringComparison.OrdinalIgnoreCase) ? WorkStatus.Pending :
                    // Same rule as the chat list: a live idle process is as finished as one that has gone; an unknown state is neither.
                    (state == "idle" || P(runtime, "status").ValueKind != JsonValueKind.String) && edge > DateTimeOffset.MinValue && edge >= start ? WorkStatus.EndedMetadata : state == "idle" ? WorkStatus.Idle : WorkStatus.UnknownIdle;
                WorkMonitorTrace? t = null; string? transcript = null;
                if (Guid.TryParse(cli, out _))
                {
                    transcript = ClaudePath(cli);
                }
                if (transcript is not null)
                {
                    try { t = Trace(transcript, false, token, status is WorkStatus.Running or WorkStatus.Pending, details && WantsDispatches(transcript, status, ConversationRules.Time(S(m, "lastActivityAt")))); Quality("Claude " + id, t.Limited, t.Damaged); }
                    catch (Exception e) when (Failure(e)) { _notices.Add("Claude " + id + "：transcript 不可用，模型/Plan 未证实"); }
                }
                else _notices.Add("Claude " + id + "：cliSessionId transcript 缺失或不唯一");
                // A matching user record can carry an unfinished plan across turns. An unseen user turn cannot.
                // A message sent while the turn runs is recorded as queued, not as a user turn: same turn, same plan.
                var metadataTurn = S(m, "latestUserFrameId");
                if (metadataTurn.Length == 0) metadataTurn = S(m, "turnId");
                if (t is not null && start != t.QueuedAt && (metadataTurn.Length > 0 ? metadataTurn != t.Turn :
                    start > (t.StartedAt ?? DateTimeOffset.MinValue) && userFrame != t.StartedAt))
                    t = t with { Plan = [], Model = "" };
                all.Add(new("Claude:" + id, "Claude", id, Safe(S(m, "title")), Safe(S(m, "cwd")), "", "Claude / " + id,
                    t?.Model is { Length: > 0 } ? Safe(t.Model) + "（实际 message.model）" : ConfigModel(S(m, "model")), status,
                    "正式 sessionId/cliSessionId；活 PID 状态=" + Safe(state), t?.Turn ?? "", ConversationRules.Time(S(m, "lastActivityAt")), t?.Plan ?? [], cli)
                { ModelId = t?.Model is { Length: > 0 } ? t.Model : S(m, "model"), ModelObserved = !string.IsNullOrEmpty(t?.Model),
                    Dispatches = details ? ReadDispatches(transcript, status, ConversationRules.Time(S(m, "lastActivityAt")), token) : [],
                    TaskTitle = t?.What ?? "", StartedAt = t?.StartedAt, EndedAt = WorkStatus.IsEnded(status) && edge > DateTimeOffset.MinValue ? edge : null, ProjectPath = S(m, "cwd") });
                if (details && t is not null) AddClaudeAssignments(all, id, S(m, "cwd"), transcript!, t, token);
            }
            catch (Exception e) when (Failure(e)) { _notices.Add("Claude：一份会话元数据损坏，其他会话继续"); }
        }
        foreach (var r in live.GroupBy(r => S(r, "sessionId")).Select(g => g.OrderByDescending(r => ConversationRules.Time(S(r, "statusUpdatedAt"))).First()))
        {
            token.ThrowIfCancellationRequested(); var cli = S(r, "sessionId");
            if (!Guid.TryParse(cli, out _) || all.Any(t => t.Host == "Claude" && t.ProviderSessionId == cli)) continue;
            WorkMonitorTrace? t = null; string? transcript = null;
            var state = S(r, "status"); var status = state == "busy" ? WorkStatus.Running : state.Contains("waiting", StringComparison.OrdinalIgnoreCase) ? WorkStatus.Pending : state == "idle" ? WorkStatus.Idle : WorkStatus.Unknown;
            try { transcript = ClaudePath(cli); if (transcript is not null) { t = Trace(transcript, false, token, status is WorkStatus.Running or WorkStatus.Pending, details && WantsDispatches(transcript, status, ConversationRules.Time(S(r, "statusUpdatedAt")))); Quality("Claude CLI " + cli, t.Limited, t.Damaged); } }
            catch (Exception e) when (Failure(e)) { _notices.Add("Claude CLI：transcript 不可用，保留活 runtime"); }
            all.Add(new("Claude:" + cli, "Claude", cli, Title(S(r, "name")), Safe(S(r, "cwd")), "", "Claude CLI / " + cli,
                t?.Model is { Length: > 0 } ? Safe(t.Model) + "（实际 message.model）" : ConfigModel(""), status,
                "活 runtime sessionId 精确关联；状态=" + Safe(state), t?.Turn ?? "", ConversationRules.Time(S(r, "statusUpdatedAt")), t?.Plan ?? [], cli)
            { ModelId = t?.Model ?? "", ModelObserved = !string.IsNullOrEmpty(t?.Model), Dispatches = details ? ReadDispatches(transcript, status, ConversationRules.Time(S(r, "statusUpdatedAt")), token) : [],
                TaskTitle = t?.What ?? "", StartedAt = t?.StartedAt, ProjectPath = S(r, "cwd") });
            if (details && t is not null) AddClaudeAssignments(all, cli, S(r, "cwd"), transcript!, t, token);
        }
    }
    private static bool WantsDispatches(string path, string status, DateTimeOffset activity)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-30);
        try { return status is WorkStatus.Running or WorkStatus.Pending || activity >= cutoff || File.GetLastWriteTimeUtc(SafeFiles.LocalStampFile(path, ".jsonl")) >= cutoff; }
        catch (Exception e) when (Failure(e)) { return false; }
    }
    private IReadOnlyList<DispatchEvidence> ReadDispatches(string? path, string status, DateTimeOffset activity, CancellationToken token)
    {
        if (path is null || _dispatches is null) return [];
        try { return WantsDispatches(path, status, activity) ? _dispatches.Read(path, token) : _dispatches.Cached(path, token); }
        catch (Exception e) when (Failure(e)) { return []; }
    }

    private void AddClaudeAssignments(List<WorkMonitorTask> all, string parent, string cwd, string transcript, WorkMonitorTrace trace, CancellationToken token)
    {
        foreach (var s in trace.Spawns.Take(40))
        {
            WorkMonitorTrace? child = null;
            // A structured result's agentId is the only permitted link to a subagent transcript.
            if (s.Child.Length > 0 && s.Child.All(c => char.IsLetterOrDigit(c) || c == '-'))
            {
                var path = Path.Combine(Path.GetDirectoryName(transcript)!, Path.GetFileNameWithoutExtension(transcript), "subagents", "agent-" + s.Child + ".jsonl");
                try { child = Trace(path, false, token); Quality("Claude 子任务", child.Limited, child.Damaged); }
                catch (Exception e) when (Failure(e)) { _notices.Add("Claude 子 transcript 不可用，调用仍显示待证实"); }
            }
            all.Add(new("Claude:" + parent + ":call:" + s.Call, "Claude", s.Child.Length > 0 ? s.Child : s.Call,
                Safe(s.Name.Length > 0 ? s.Name : s.Description), Safe(cwd), parent, "Agent / " + Safe(s.Name),
                (child?.Model is { Length: > 0 } ? Safe(child.Model) + "（实际 message.model）" : s.ResolvedModel.Length > 0 ? Safe(s.ResolvedModel) + "（实际 resolvedModel）" : "实际模型未知") + "；调用别名=" + Safe(s.Alias) + "（配置，实际未知时仅作别名）",
                s.State, "tool_use_id=" + s.Call + "；" + s.Description + "；原始调用别名=" + Safe(s.Alias),
                child?.Turn ?? "", child?.Activity ?? trace.Activity, child?.Plan ?? [])
            { ModelId = child?.Model is { Length: > 0 } ? child.Model : s.ResolvedModel.Length > 0 ? s.ResolvedModel : s.Alias,
                ModelObserved = !string.IsNullOrEmpty(child?.Model) || s.ResolvedModel.Length > 0, Role = s.Role, Description = s.Description,
                StartedAt = child?.StartedAt, EndedAt = s.EndedAt, ProjectPath = cwd, TaskTitle = s.Name });
        }
    }
    private Rows ReadNimRows()
    {
        var noticeStart = _notices.Count;
        using var db = new LocalSqlite(paths.NimDatabase);
        var columns = Columns(db, "ai_sessions", ["id", "title", "provider", "model", "agent_role", "created_by_session_id", "parent_session_id", "provider_session_id", "status", "last_activity", "workspace_id", "is_archived"]);
        var rows = db.Query($"SELECT {columns} FROM ai_sessions ORDER BY last_activity DESC LIMIT {MaxSessions + 1}");
        Quality("Nimbalyst 会话", rows.Count > MaxSessions, 0);
        var notices = _notices.Skip(noticeStart).ToArray();
        _notices.RemoveRange(noticeStart, notices.Length);
        return new(rows, [], notices);
    }
    private void ReadNim(List<WorkMonitorTask> all, CancellationToken token, bool details)
    {
        var data = _nimRows.Read(LocalStamp.Database(paths.NimDatabase), ReadNimRows);
        var rows = data.Data;
        _notices.AddRange(data.Notices);
        foreach (var r in rows.Take(MaxSessions))
        {
            token.ThrowIfCancellationRequested(); if (Value(r, "is_archived") == "1") continue;
            var provider = Value(r, "provider"); var id = Value(r, "id"); var providerId = Value(r, "provider_session_id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var host = provider.ToLowerInvariant() switch { "codex" or "openai" or "openai-codex" => "Codex", "claude" or "anthropic" or "claude-code" => "Claude", _ => "" };
            var linked = all.Where(t => t.Host == host && (t.Id == providerId || t.ProviderSessionId == providerId) && providerId.Length > 0).Take(2).ToArray();
            var exact = linked.Length == 1 ? linked[0] : null;
            WorkMonitorTrace? direct = null;
            if (exact is null && host == "Claude")
            {
                try { var transcript = ClaudePath(providerId); if (transcript is not null) { direct = Trace(transcript, false, token); Quality("Nim Claude CLI", direct.Limited, direct.Damaged); } }
                catch (Exception e) when (Failure(e)) { _notices.Add("Nim Claude CLI：精确 transcript 不可用"); }
            }
            var parent = details ? Value(r, "parent_session_id") : ""; var creator = progressOnly ? "" : Value(r, "created_by_session_id");
            var status = Value(r, "status") switch { "running" => WorkStatus.Running, "waiting_for_input" or "pending" or "queued" => WorkStatus.Pending, "idle" => WorkStatus.Idle, "completed" => WorkStatus.Ended, "error" => WorkStatus.Error, _ => WorkStatus.Unknown };
            all.Add(new("Nimbalyst:" + id, "Nimbalyst", id, Safe(Value(r, "title")), Safe(Value(r, "workspace_id")), parent,
                Safe(provider) + " / " + Safe(Value(r, "agent_role")), exact?.Model ?? (direct?.Model is { Length: > 0 } ? Safe(direct.Model) + "（实际 message.model）" : ConfigModel(Value(r, "model"))), status,
                "DB status=" + Safe(Value(r, "status")) + "；created_by_session_id=" + Safe(creator) +
                (exact is null ? direct is null ? "；provider 会话关联未证实" : "；CLI UUID 精确关联 transcript，状态仅取 Nim" : "；provider_session_id 精确关联 " + exact.Key),
                exact?.Turn ?? direct?.Turn ?? "", ConversationRules.Time(Value(r, "last_activity")), exact?.Plan ?? direct?.Plan ?? [])
            { ModelId = exact?.ModelId ?? (direct?.Model is { Length: > 0 } ? direct.Model : Value(r, "model")), ModelObserved = exact?.ModelObserved ?? !string.IsNullOrEmpty(direct?.Model),
                Effort = exact?.Effort ?? "", Role = Value(r, "agent_role"), StartedAt = exact?.StartedAt ?? direct?.StartedAt,
                EndedAt = status is WorkStatus.Ended or WorkStatus.Error ? ConversationRules.Time(Value(r, "last_activity")) : null,
                ProjectPath = exact?.ProjectPath ?? direct?.ProjectPath ?? "" });
        }
    }
}
