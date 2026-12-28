using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

internal sealed record WorkMonitorSpawn(string Call, string Turn, string Name, string Description, string Alias, string Child, string State = WorkStatus.UnverifiedCall, string ResolvedModel = "")
{
    public string Role { get; init; } = "";
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
}
internal sealed record WorkMonitorTrace(string Turn, string Model, string Effort, string Status, DateTimeOffset Activity,
    IReadOnlyList<WorkMonitorStep> Plan, IReadOnlyList<WorkMonitorSpawn> Spawns, bool Limited, int Damaged)
{
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    // When the user last wrote while the turn was running.
    public DateTimeOffset? QueuedAt { get; init; }
    public string ProjectPath { get; init; } = "";
    public string What { get; init; } = "";
    public string TaskId { get; init; } = "";
    public DateTimeOffset? SessionStartedAt { get; init; }
    public IReadOnlyList<DispatchEvidence> Dispatches { get; init; } = [];
}

internal static class WorkMonitorParsing
{
    // Project immediately: retain lifecycle, model, structured plans and dispatch metadata only.
    internal static JsonElement? CodexProjection(JsonElement root, HashSet<string> spawnCalls, string cwd, bool progressOnly = false)
    {
        var type = S(root, "type"); var p = P(root, "payload"); var kind = S(p, "type");
        object? payload = null;
        if (type == "session_meta") return JsonSerializer.SerializeToElement(new { type = "session_start",
            timestamp = string.IsNullOrEmpty(S(p, "timestamp")) ? S(root, "timestamp") : S(p, "timestamp"), cwd = S(p, "cwd") });
        if (!progressOnly && type == "event_msg" && kind == "user_message") return JsonSerializer.SerializeToElement(new { type = "user_task", what = DispatchReader.Summary(S(p, "message"), cwd), task_id = DispatchReader.TaskId(S(p, "message"), cwd) });
        if (!progressOnly && type == "response_item" && kind == "message" && S(p, "role") == "user") return JsonSerializer.SerializeToElement(new { type = "user_task", what = DispatchReader.Summary(string.Join("\n", Array(P(p, "content")).Select(c => S(c, "text"))), cwd), task_id = DispatchReader.TaskId(string.Join("\n", Array(P(p, "content")).Select(c => S(c, "text"))), cwd) });
        if (type == "turn_context") payload = new { turn_id = S(p, "turn_id"), model = S(p, "model"), effort = S(p, "effort") };
        else if (type == "event_msg" && kind is "task_started" or "task_complete" or "turn_aborted") payload = new { type = kind, turn_id = S(p, "turn_id") };
        else if (type == "event_msg" && kind is "plan" or "update_plan") payload = new { type = kind, turn_id = S(p, "turn_id"), plan = Steps(P(p, "plan"), "step").Select(s => new { step = s.Content, status = s.Status }) };
        else if (type == "response_item" && kind == "function_call")
        {
            var name = S(p, "name").Split('.').Last();
            if (name != "update_plan" && (progressOnly || name != "spawn_agent")) return JsonSerializer.SerializeToElement(new { type = "work_monitor_activity", timestamp = S(root, "timestamp"), turn_id = S(p, "turn_id") });
            if (name == "spawn_agent") spawnCalls.Add(S(p, "call_id"));
            using var args = JsonDocument.Parse(S(p, "arguments")); var a = args.RootElement;
            payload = new { type = kind, name, call_id = S(p, "call_id"), turn_id = S(p, "turn_id"),
                plan = Steps(P(a, "plan"), "step").Select(s => new { step = s.Content, status = s.Status }),
                task_name = Safe(S(a, "task_name")), message = Safe(S(a, "message"), 2000), model = S(a, "model") };
        }
        else if (type == "response_item" && kind == "function_call_output")
        {
            if (!spawnCalls.Contains(S(p, "call_id"))) return null;
            // Tool output must be structured JSON with an explicit agent id. Never mine free text.
            var output = P(p, "output"); JsonDocument? parsed = null;
            try
            {
                if (output.ValueKind == JsonValueKind.String) { parsed = JsonDocument.Parse(output.GetString()!); output = parsed.RootElement; }
                var id = S(output, "agent_id"); if (id.Length == 0) return null;
                payload = new { type = kind, call_id = S(p, "call_id"), agent_id = id };
            }
            catch (JsonException) { return null; }
            finally { parsed?.Dispose(); }
        }
        return payload is null ? null : JsonSerializer.SerializeToElement(new { type, timestamp = S(root, "timestamp"), payload });
    }

    // One-shot reads (tests, tools): the fixed tail window, folded the same way the live scanner folds.
    internal static WorkMonitorTrace Codex(string path, DateTimeOffset now, CancellationToken token = default)
    {
        var fold = new CodexFold();
        var records = Tail(path, fold.Project, out var limited, out var damaged, token);
        if (new FileInfo(path).Length > MaxBytes) fold.Prime(ReadCodexHead(path, token));
        foreach (var record in records) fold.Apply(record, -1);
        fold.Limited = limited; fold.Damaged = damaged;
        return fold.ToTrace(now);
    }
    internal const int HeadBytes = 512 * 1024;
    // The first 512 KB of a rollout: session_meta, the first task_started and the turn_context of that turn
    // (about 166 KB in a real 18 MB rollout). Bounded, one read, projected like every other record.
    internal static IReadOnlyList<JsonElement> ReadCodexHead(string path, CancellationToken token)
    {
        List<JsonElement> found = [];
        try
        {
            using var file = TranscriptLines.Open(path);
            var buffer = new byte[(int)Math.Min(HeadBytes, file.Length)]; var read = 0;
            while (read < buffer.Length) { var count = file.Read(buffer, read, buffer.Length - read); if (count == 0) break; read += count; }
            var span = buffer.AsSpan(0, read);
            if (file.Length > read) { var cut = span.LastIndexOf((byte)'\n'); span = cut < 0 ? [] : span[..cut]; }
            bool session = false, started = false, context = false; string turn = "";
            while (!span.IsEmpty && !(session && started && context))
            {
                token.ThrowIfCancellationRequested();
                var end = span.IndexOf((byte)'\n'); var line = end < 0 ? span : span[..end]; span = end < 0 ? [] : span[(end + 1)..];
                if (line.Length > MaxLineBytes || !(line.IndexOf("\"session_meta\""u8) >= 0 || line.IndexOf("\"task_started\""u8) >= 0 || line.IndexOf("\"turn_context\""u8) >= 0)) continue;
                try
                {
                    if (line.StartsWith("\uFEFF"u8)) line = line[3..];
                    var reader = new Utf8JsonReader(line);
                    using var doc = JsonDocument.ParseValue(ref reader); var root = doc.RootElement; var type = S(root, "type"); var kind = S(P(root, "payload"), "type");
                    if (!session && type == "session_meta") { session = true; if (CodexProjection(root, [], "") is { } m) found.Add(m); }
                    else if (!started && type == "event_msg" && kind == "task_started" && S(P(root, "payload"), "turn_id").Length > 0)
                    { started = true; turn = S(P(root, "payload"), "turn_id"); if (CodexProjection(root, [], "") is { } t) found.Add(t); }
                    else if (started && !context && type == "turn_context" && S(P(root, "payload"), "turn_id") == turn)
                    { context = true; if (CodexProjection(root, [], "") is { } c) found.Add(c); }
                }
                catch (Exception e) when (Failure(e)) { }
            }
        }
        catch (Exception e) when (Failure(e)) { }
        return found;
    }

    internal static JsonElement? ClaudeProjection(JsonElement r, bool taskSummary = false, bool progressOnly = false)
    {
        var type = S(r, "type"); var message = P(r, "message");
        if (type == "queue-operation") return progressOnly ? null : AgentNotice(r);
        if (type == "attachment")
            return S(P(r, "attachment"), "type") == "queued_command" ? JsonSerializer.SerializeToElement(new { type = "queued", timestamp = S(r, "timestamp") }) : null;
        if (type is not ("assistant" or "user")) return null;
        // Replayed history (api-request-blob and the like) has another type; a line with no time cannot be placed.
        if (type == "assistant" && S(r, "timestamp").Length == 0) return null;
        var content = Array(P(message, "content")).ToArray();
        if (type == "user")
        {
            // Tool results are not a new user turn. Injected reminders and compact summaries are not the user's task.
            var isTool = content.Any(c => S(c, "type") == "tool_result");
            var result = P(r, "toolUseResult");
            var flagged = S(r, "isCompactSummary") is "True" or "true" || S(r, "isMeta") is "True" or "true" || S(r, "isVisibleInTranscriptOnly") is "True" or "true";
            var texts = P(message, "content").ValueKind == JsonValueKind.String ? [S(message, "content")] : content.Where(c => S(c, "type") == "text").Select(c => S(c, "text")).ToArray();
            var real = texts.Where(t => !Injected(t)).ToArray();
            var boundary = !isTool && !flagged && !(texts.Length > 0 && real.Length == 0);
            if (progressOnly) return JsonSerializer.SerializeToElement(new { type, uuid = S(r, "uuid"), timestamp = S(r, "timestamp"), boundary });
            return JsonSerializer.SerializeToElement(new { type, uuid = S(r, "uuid"), timestamp = S(r, "timestamp"),
                what = !boundary || !taskSummary || !real.Any(t => t.Trim().Length > 0) ? "" : DispatchReader.Summary(string.Join("\n", real), S(r, "cwd")),
                boundary,
                results = content.Where(c => S(c, "type") == "tool_result").Select(c => new { call = S(c, "tool_use_id"), failed = S(c, "is_error") }),
                resultCall = S(r, "toolUseId"), agent = S(result, "agentId"), status = S(result, "status"), resolvedModel = S(result, "resolvedModel") });
        }
        var tools = new List<object>();
        foreach (var c in content.Where(c => S(c, "type") == "tool_use"))
        {
            var name = S(c, "name"); var input = P(c, "input");
            if (name is "mcp__ccd_turn__update_plan" or "TodoWrite")
                tools.Add(new { name, id = S(c, "id"),
                    items = Array(P(input, name == "TodoWrite" ? "todos" : "items")).Where(p => !string.IsNullOrWhiteSpace(S(p, "content"))).Take(100)
                        .Select(p => new { id = S(p, "id"), content = Safe(S(p, "content"), 2000), status = Safe(S(p, "status"), 60) }),
                    advance = S(input, "advance") is "True" or "true", done = Tokens(P(input, "done")), start = Tokens(P(input, "start")) });
            else if (!progressOnly && name is "Agent" or "Task") tools.Add(new { name, id = S(c, "id"), description = Safe(S(input, "description")), model = S(input, "model"), task_name = S(input, "name"), role = S(input, "subagent_type") });
        }
        return JsonSerializer.SerializeToElement(new { type, uuid = S(r, "uuid"), timestamp = S(r, "timestamp"), cwd = S(r, "cwd"), model = S(message, "model"), tools });
    }
    private static readonly System.Text.RegularExpressions.Regex NoticeCall = new(@"<tool-use-id>\s*([^<\s]+)\s*</tool-use-id>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex NoticeStatus = new(@"<status>\s*([A-Za-z_]+)\s*</status>", System.Text.RegularExpressions.RegexOptions.Compiled);
    // A finished background agent is reported by a queued task notification. Keep its tool-use id and status, nothing else.
    private static JsonElement? AgentNotice(JsonElement r)
    {
        var content = S(r, "content");
        if (S(r, "operation") != "enqueue" || S(r, "timestamp").Length == 0 || !content.Contains("<task-notification>", StringComparison.Ordinal)) return null;
        var call = NoticeCall.Match(content); var status = NoticeStatus.Match(content);
        if (!call.Success || !status.Success) return null;
        var word = status.Groups[1].Value.ToLowerInvariant();
        if (word is "running" or "started" or "async_launched") return null;
        return JsonSerializer.SerializeToElement(new { type = "agent_notice", timestamp = S(r, "timestamp"), call = call.Groups[1].Value, status = word });
    }
    private static bool Injected(string text) => text.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal) || text.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal);
    private static string[] Tokens(JsonElement e)
    {
        var values = e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToArray() : [e];
        return values.Where(v => v.ValueKind is JsonValueKind.String or JsonValueKind.Number).Select(v => v.ToString()).Take(100).ToArray();
    }

    internal static WorkMonitorTrace Claude(string path, CancellationToken token = default, bool includeDispatches = true)
    {
        var fold = new ClaudeFold();
        var records = Tail(path, fold.Project, out var limited, out var damaged, token);
        foreach (var record in records) fold.Apply(record, -1);
        fold.Limited = limited; fold.Damaged = damaged;
        return fold.ToTrace(DateTimeOffset.UtcNow) with { Dispatches = includeDispatches ? new DispatchScanner().Read(path, token) : [] };
    }

    internal static JsonElement? RouteProjection(JsonElement r) => JsonSerializer.SerializeToElement(new
    {
        time = S(r, "time"), projectRoot = S(r, "projectRoot"), taskId = S(r, "taskId"), phaseId = S(r, "phaseId"), kind = S(r, "kind"),
        managerId = P(r, "manager").ValueKind == JsonValueKind.Object ? S(P(r, "manager"), "sessionId") : S(r, "manager"), managerModel = S(P(r, "manager"), "model"),
        decision = new { executor = S(P(r, "decision"), "executor"), model = S(P(r, "decision"), "model"), reasoningEffort = S(P(r, "decision"), "reasoningEffort"),
            status = S(P(r, "decision"), "status"), dispatchAllowed = S(P(r, "decision"), "dispatchAllowed") }
    });
    internal static IReadOnlyList<WorkMonitorRoute> Routes(FileStream file, out bool limited, out int damaged, CancellationToken token = default) =>
        Tail(file, RouteProjection, out limited, out damaged, token).Where(r => S(r, "taskId").Length > 0)
        .GroupBy(r => JsonSerializer.Serialize(new[] { S(r, "projectRoot"), S(r, "taskId"), S(r, "phaseId") }))
        .Select(g =>
        {
            var r = g.OrderBy(r => ConversationRules.Time(S(r, "time"))).Last(); var d = P(r, "decision");
            var ready = S(d, "dispatchAllowed") is "True" or "true";
            var hold = S(d, "dispatchAllowed") is "False" or "false";
            return new WorkMonitorRoute(g.Key, Safe(S(r, "projectRoot")), Safe(S(r, "taskId")), Safe(S(r, "phaseId")), Safe(S(r, "kind")),
                Safe(S(d, "executor")), Safe(S(d, "model")), Safe(S(d, "reasoningEffort")), ready ? "READY" : hold ? "HOLD" : "UNKNOWN",
                ready ? "路由就绪，派发未证实" : hold ? "暂停/未派发" : "缺少派发决定", ConversationRules.Time(S(r, "time"))) { ManagerId = S(r, "managerId"), ManagerModel = S(r, "managerModel") };
        }).OrderByDescending(r => r.Time).ToArray();
}
