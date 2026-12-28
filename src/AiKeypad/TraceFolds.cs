using System.Collections.Generic;
using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

// What a long transcript has said so far, folded record by record. A checkpoint keeps ids, counters and the
// byte offsets of the few records that carry text (task, plan lineage, dispatch calls); it never keeps that text.
internal sealed class SpawnSnapshot
{
    public string Call { get; set; } = "";
    public string Turn { get; set; } = "";
    public long Offset { get; set; } = -1;
    public string Child { get; set; } = "";
    public string ResolvedModel { get; set; } = "";
    public string State { get; set; } = "";
    public DateTimeOffset? EndedAt { get; set; }
}
internal sealed class PlanOffset
{
    public long Offset { get; set; }
    public string Id { get; set; } = "";
}
internal sealed class FoldSnapshot
{
    public string Turn { get; set; } = "";
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Terminal { get; set; }
    public DateTimeOffset Activity { get; set; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Ended { get; set; }
    public DateTimeOffset? Queued { get; set; }
    public DateTimeOffset? SessionStart { get; set; }
    public string Cwd { get; set; } = "";
    public long WhatOffset { get; set; } = -1;
    public List<PlanOffset> Plan { get; set; } = [];
    public bool PlanLost { get; set; }
    public List<SpawnSnapshot> Spawns { get; set; } = [];
    public Dictionary<string, string> Outputs { get; set; } = [];
    // What the first 512 KB of a long rollout said about its first turn (model, effort, start); empty when never needed.
    public string HeadTurn { get; set; } = "";
    public string HeadModel { get; set; } = "";
    public string HeadEffort { get; set; } = "";
    public DateTimeOffset? HeadStarted { get; set; }
}

internal static class RecordReader
{
    // One bounded line at a known byte offset. Null when the file no longer has a whole record there.
    internal static JsonElement? ReadAt(string path, long offset)
    {
        if (offset < 0) return null;
        try
        {
            using var file = TranscriptLines.Open(path);
            if (offset >= file.Length) return null;
            file.Position = offset;
            var bytes = new List<byte>();
            var chunk = new byte[16 * 1024];
            while (bytes.Count <= MaxLineBytes)
            {
                var count = file.Read(chunk, 0, chunk.Length);
                if (count == 0) return null;
                var end = System.Array.IndexOf(chunk, (byte)'\n', 0, count);
                bytes.AddRange(end < 0 ? chunk.AsSpan(0, count).ToArray() : chunk.AsSpan(0, end).ToArray());
                if (end >= 0)
                {
                    var line = bytes.ToArray().AsSpan();
                    if (line.StartsWith("﻿"u8)) line = line[3..];
                    var reader = new Utf8JsonReader(line);
                    using var doc = JsonDocument.ParseValue(ref reader);
                    return doc.RootElement.Clone();
                }
            }
            return null;
        }
        catch (Exception e) when (Failure(e)) { return null; }
    }
}

internal abstract class TraceFold
{
    internal bool Limited { get; set; }
    internal int Damaged { get; set; }
    internal void Oversized() { Limited = true; if (Damaged < int.MaxValue) Damaged++; }
    internal abstract bool Wants(ReadOnlySpan<byte> line);
    // Reduces a raw record to the few fields the fold keeps. Order matters: callers project in file order.
    internal abstract JsonElement? Project(JsonElement raw);
    internal abstract void Apply(JsonElement projected, long lineStart);
    internal void Gap() => Apply(JsonSerializer.SerializeToElement(new { type = "work_monitor_gap" }), -1);
    internal void Consume(JsonElement raw, long lineStart) { if (Project(raw) is { } projected) Apply(projected, lineStart); }
    internal abstract WorkMonitorTrace ToTrace(DateTimeOffset now);
    internal abstract FoldSnapshot Snapshot();
    internal abstract bool Restore(FoldSnapshot snapshot, string path);
    protected static DateTimeOffset? ValidTime(DateTimeOffset time) => time == DateTimeOffset.MinValue ? null : time;
}

internal sealed class CodexFold(bool progressOnly = false) : TraceFold
{
    private string _turn = "", _model = "", _effort = "", _status = WorkStatus.Unknown, _what = "", _taskId = "", _cwd = "";
    private DateTimeOffset _activity = DateTimeOffset.MinValue;
    private IReadOnlyList<WorkMonitorStep> _plan = [];
    private bool _terminal;
    private DateTimeOffset? _started, _ended, _sessionStart;
    private long _whatOffset = -1, _planOffset = -1;
    private string _headTurn = "", _headModel = "", _headEffort = "";
    private DateTimeOffset? _headStarted;
    private readonly HashSet<string> _spawnCalls = [];
    private readonly OrderedDictionary<string, (WorkMonitorSpawn Spawn, long Offset)> _calls = [];
    private readonly Dictionary<string, string> _outputs = [];
    private const int MaxCalls = 200;

    internal override bool Wants(ReadOnlySpan<byte> line) =>
        line.IndexOf("\"function_call\""u8) >= 0 || line.IndexOf("agent_id"u8) >= 0 || line.IndexOf("\"turn_context\""u8) >= 0
        || line.IndexOf("\"session_meta\""u8) >= 0 || line.IndexOf("\"task_started\""u8) >= 0 || line.IndexOf("\"task_complete\""u8) >= 0
        || line.IndexOf("\"turn_aborted\""u8) >= 0 || line.IndexOf("\"user_message\""u8) >= 0 || line.IndexOf("\"update_plan\""u8) >= 0
        || line.IndexOf("\"plan\""u8) >= 0 || line.IndexOf("\"role\":\"user\""u8) >= 0;

    internal override JsonElement? Project(JsonElement raw)
    {
        if (S(raw, "type") == "session_meta") _cwd = S(P(raw, "payload"), "cwd");
        return WorkMonitorParsing.CodexProjection(raw, _spawnCalls, _cwd, progressOnly);
    }

    // Facts from the head of a rollout longer than the tail window: used only for the very turn they describe.
    internal void Prime(IEnumerable<JsonElement> head)
    {
        foreach (var root in head)
        {
            var p = P(root, "payload"); var id = S(p, "turn_id");
            if (S(root, "type") == "session_start") Apply(root, 0);
            else if (S(root, "type") == "event_msg" && S(p, "type") == "task_started" && _headTurn.Length == 0 && id.Length > 0)
            { _headTurn = id; _headStarted = ValidTime(ConversationRules.Time(S(root, "timestamp"))); }
            else if (S(root, "type") == "turn_context" && id.Length > 0 && id == _headTurn && _headModel.Length == 0) { _headModel = S(p, "model"); _headEffort = S(p, "effort"); }
        }
    }

    private void ResetTurn() { _plan = []; _planOffset = -1; _model = ""; _effort = ""; }

    internal override void Apply(JsonElement root, long start)
    {
        var type = S(root, "type"); var p = P(root, "payload"); var kind = S(p, "type");
        var id = S(p, "turn_id"); var time = ConversationRules.Time(S(root, "timestamp"));
        if (type == "session_start") { _sessionStart = ValidTime(time); if (S(root, "cwd").Length > 0) _cwd = S(root, "cwd"); return; }
        if (type == "user_task") { _what = S(root, "what"); _taskId = S(root, "task_id"); _whatOffset = start; return; }
        if (type == "work_monitor_activity")
        { var activityTurn = S(root, "turn_id"); if (_turn.Length > 0 && !_terminal && (activityTurn.Length == 0 || activityTurn == _turn) && time > _activity) _activity = time; return; }
        if (type == "work_monitor_gap") { _turn = ""; _model = ""; _effort = ""; _status = WorkStatus.UnknownGap; _plan = []; _planOffset = -1; _terminal = false; _started = _ended = null; return; }
        if (type == "event_msg" && kind == "task_started")
        {
            if (id.Length == 0) { _turn = ""; _plan = []; _planOffset = -1; _model = ""; _status = WorkStatus.UnknownNoTurn; return; }
            if (_turn == id && _terminal) return;
            if (_turn != id) ResetTurn();
            _turn = id; _terminal = false; _status = WorkStatus.Running; _activity = time; _started = ValidTime(time); _ended = null;
        }
        else if (type == "event_msg" && kind is "task_complete" or "turn_aborted")
        {
            if (id.Length == 0 || (_turn.Length > 0 && _turn != id)) return;
            if (_turn != id) { _turn = id; _plan = []; _planOffset = -1; _model = ""; }
            _terminal = true; _status = kind == "task_complete" ? WorkStatus.Ended : WorkStatus.Aborted; _activity = time; _ended = ValidTime(time);
        }
        else if (type == "turn_context")
        {
            if (id.Length == 0 || (_turn.Length > 0 && id != _turn)) return;
            if (_turn.Length == 0) _turn = id;
            _model = S(p, "model"); _effort = S(p, "effort");
            if (!_terminal && time > _activity) _activity = time;
        }
        else if (type == "event_msg" && kind is "plan" or "update_plan")
        { if (_turn.Length > 0 && id == _turn && !_terminal) { _plan = Steps(P(p, "plan"), "step"); _planOffset = start; if (time > _activity) _activity = time; } }
        else if (type == "response_item" && kind == "function_call")
        {
            if (_turn.Length == 0 || _terminal || (id.Length > 0 && id != _turn)) return;
            if (time > _activity) _activity = time;
            if (S(p, "name") == "update_plan") { _plan = Steps(P(p, "plan"), "step"); _planOffset = start; }
            if (S(p, "name") == "spawn_agent" && S(p, "call_id").Length > 0)
            {
                var call = S(p, "call_id");
                _calls.Remove(call);
                _calls[call] = (new(call, _turn, S(p, "task_name"), S(p, "message"), S(p, "model"), ""), start);
                while (_calls.Count > MaxCalls) _calls.RemoveAt(0);
            }
        }
        else if (kind == "function_call_output") { if (_calls.ContainsKey(S(p, "call_id"))) _outputs[S(p, "call_id")] = S(p, "agent_id"); }
    }

    internal override WorkMonitorTrace ToTrace(DateTimeOffset now)
    {
        var status = _status;
        if (status == WorkStatus.Running && (_activity == DateTimeOffset.MinValue || now - _activity > TimeSpan.FromMinutes(10))) status = WorkStatus.StaleRunning;
        var head = _turn.Length > 0 && _turn == _headTurn;
        return new(_turn, _model.Length > 0 || !head ? _model : _headModel, _effort.Length > 0 || !head ? _effort : _headEffort, status, _activity, _plan,
            _calls.Values.Select(c => _outputs.TryGetValue(c.Spawn.Call, out var child) ? c.Spawn with { Child = child } : c.Spawn).ToArray(), Limited, Damaged)
        { StartedAt = _started ?? (head ? _headStarted : null), EndedAt = _ended, SessionStartedAt = _sessionStart, What = _what, TaskId = _taskId };
    }

    internal override FoldSnapshot Snapshot() => new()
    {
        Turn = _turn, Model = _model, Effort = _effort, Status = _status, Terminal = _terminal, Activity = _activity, Started = _started, Ended = _ended,
        SessionStart = _sessionStart, Cwd = _cwd, WhatOffset = _whatOffset,
        Plan = _planOffset >= 0 ? [new() { Offset = _planOffset }] : [],
        Spawns = _calls.Values.Select(c => new SpawnSnapshot { Call = c.Spawn.Call, Turn = c.Spawn.Turn, Offset = c.Offset }).ToList(),
        Outputs = _calls.Keys.Where(_outputs.ContainsKey).ToDictionary(k => k, k => _outputs[k]),
        HeadTurn = _headTurn, HeadModel = _headModel, HeadEffort = _headEffort, HeadStarted = _headStarted
    };

    internal override bool Restore(FoldSnapshot s, string path)
    {
        _turn = s.Turn; _model = s.Model; _effort = s.Effort; _status = s.Status; _terminal = s.Terminal; _activity = s.Activity;
        _started = s.Started; _ended = s.Ended; _sessionStart = s.SessionStart; _cwd = s.Cwd; _whatOffset = s.WhatOffset;
        _headTurn = s.HeadTurn; _headModel = s.HeadModel; _headEffort = s.HeadEffort; _headStarted = s.HeadStarted;
        if (s.WhatOffset >= 0)
        {
            if (RecordReader.ReadAt(path, s.WhatOffset) is not { } raw || Project(raw) is not { } task || S(task, "type") != "user_task") return false;
            _what = S(task, "what"); _taskId = S(task, "task_id");
        }
        if (s.Plan.Count > 0)
        {
            if (RecordReader.ReadAt(path, s.Plan[0].Offset) is not { } raw || Project(raw) is not { } record) return false;
            _plan = Steps(P(P(record, "payload"), "plan"), "step"); _planOffset = s.Plan[0].Offset;
        }
        foreach (var call in s.Spawns)
        {
            _spawnCalls.Add(call.Call);
            if (RecordReader.ReadAt(path, call.Offset) is not { } raw || Project(raw) is not { } record || S(P(record, "payload"), "name") != "spawn_agent") return false;
            var payload = P(record, "payload");
            _calls[call.Call] = (new(call.Call, call.Turn, S(payload, "task_name"), S(payload, "message"), S(payload, "model"), ""), call.Offset);
        }
        foreach (var output in s.Outputs) _outputs[output.Key] = output.Value;
        return true;
    }
}

internal sealed record PlanItem(string Id, string Content, string Status);

internal sealed class ClaudeFold(bool progressOnly = false) : TraceFold
{
    private string _turn = "", _model = "", _cwd = "", _what = "";
    private DateTimeOffset _activity = DateTimeOffset.MinValue;
    private DateTimeOffset? _started, _queued;
    private long _whatOffset = -1;
    private List<PlanItem> _plan = [];
    private readonly List<PlanOffset> _lineage = [];
    private bool _lineageLost;
    private readonly OrderedDictionary<string, (WorkMonitorSpawn Spawn, long Offset)> _calls = [];
    private readonly HashSet<string> _seen = [];
    private readonly Queue<string> _seenOrder = new();
    private const int MaxCalls = 40, MaxLineage = 1500, MaxSeen = 8192;

    internal override bool Wants(ReadOnlySpan<byte> line) => line.IndexOf("\"assistant\""u8) >= 0 || line.IndexOf("\"user\""u8) >= 0 || line.IndexOf("\"queue-operation\""u8) >= 0 || line.IndexOf("\"queued_command\""u8) >= 0;
    internal override JsonElement? Project(JsonElement raw) => WorkMonitorParsing.ClaudeProjection(raw, !progressOnly, progressOnly);

    private bool FirstSighting(string id, string time)
    {
        if (id.Length == 0) return true;
        var key = id + "|" + time;
        if (!_seen.Add(key)) return false;
        _seenOrder.Enqueue(key);
        while (_seenOrder.Count > MaxSeen) _seen.Remove(_seenOrder.Dequeue());
        return true;
    }

    private int Find(string token)
    {
        if (token.Length == 0) return -1;
        var byId = _plan.FindIndex(i => i.Id.Length > 0 && i.Id == token);
        if (byId >= 0) return byId;
        // The real tool numbers steps from 1; a number outside the plan is ignored, never wrapped or clamped.
        if (int.TryParse(token, out var number)) return number >= 1 && number <= _plan.Count ? number - 1 : -1;
        return _plan.FindIndex(i => i.Content == token);
    }
    private void Mark(string token, string status) { var index = Find(token); if (index >= 0) _plan[index] = _plan[index] with { Status = status }; }

    private void ApplyPlan(JsonElement tool)
    {
        var items = Array(P(tool, "items")).Select(i => new PlanItem(S(i, "id"), S(i, "content"), S(i, "status"))).ToList();
        if (items.Count > 0) _plan = items;
        if (_plan.Count == 0) return;
        if (S(tool, "advance") == "True")
        {
            var current = _plan.FindIndex(i => i.Status == "in_progress");
            if (current >= 0) _plan[current] = _plan[current] with { Status = "completed" };
            var next = _plan.FindIndex(current + 1, i => i.Status == "pending");
            if (next >= 0) _plan[next] = _plan[next] with { Status = "in_progress" };
        }
        foreach (var done in Array(P(tool, "done"))) Mark(done.ToString(), "completed");
        foreach (var begin in Array(P(tool, "start"))) Mark(begin.ToString(), "in_progress");
    }

    private void Reset() { _turn = ""; _model = ""; _plan = []; _lineage.Clear(); _lineageLost = false; _started = _queued = null; _cwd = ""; }

    internal override void Apply(JsonElement r, long start)
    {
        var type = S(r, "type");
        if (type == "work_monitor_gap") { Reset(); return; }
        if (type == "queued") { _queued = ValidTime(ConversationRules.Time(S(r, "timestamp"))); return; }
        if (type == "agent_notice")
        {
            // Only the tool-use id and the final status are taken from a task notification; the latest one wins.
            if (_calls.TryGetValue(S(r, "call"), out var noticed))
                _calls[noticed.Spawn.Call] = (noticed.Spawn with
                {
                    State = S(r, "status") switch { "completed" => WorkStatus.EndedAgent, "failed" or "error" => WorkStatus.ErrorAgent, _ => WorkStatus.AbortedAgent },
                    EndedAt = ValidTime(ConversationRules.Time(S(r, "timestamp")))
                }, noticed.Offset);
            return;
        }
        if (type == "user")
        {
            if (S(r, "boundary") == "True")
            {
                // "继续" is a new user message on the same plan: only the turn changes. The plan, model and directory stay
                // until a new non-empty item list replaces the plan, unless the plan was already finished.
                _what = S(r, "what"); _whatOffset = start; _turn = S(r, "uuid");
                _started = ValidTime(ConversationRules.Time(S(r, "timestamp")));
                // The user's message is itself activity: the turn is not older than the plan it carries.
                if (_started is { } begun && begun > _activity) _activity = begun;
                if (_plan.Count > 0 && _plan.All(i => i.Status == "completed")) { _plan = []; _lineage.Clear(); _lineageLost = false; }
            }
            var results = Array(P(r, "results")).ToArray();
            // The root toolUseResult belongs to exactly one tool result, never all results in a batch.
            foreach (var result in results.Where(result => S(r, "resultCall").Length > 0 ? S(result, "call") == S(r, "resultCall") : results.Length == 1))
                if (_calls.TryGetValue(S(result, "call"), out var call))
                {
                    var ended = S(r, "status").ToLowerInvariant() is "completed" or "complete" or "failed" or "error" or "cancelled" or "canceled" or "aborted" || S(result, "failed") is "True" or "true";
                    _calls[call.Spawn.Call] = (call.Spawn with
                    {
                        Child = S(r, "agent"), ResolvedModel = S(r, "resolvedModel"),
                        State = S(result, "failed") is "True" or "true" ? WorkStatus.ErrorAgent : S(r, "status").ToLowerInvariant() switch
                        {
                            "completed" or "complete" => WorkStatus.EndedAgent,
                            "failed" or "error" => WorkStatus.ErrorAgent,
                            "cancelled" or "canceled" or "aborted" => WorkStatus.AbortedAgent,
                            "async_launched" => WorkStatus.Running,
                            _ => WorkStatus.UnverifiedAgent
                        },
                        EndedAt = ended ? ValidTime(ConversationRules.Time(S(r, "timestamp"))) : null
                    }, call.Offset);
                }
            return;
        }
        if (_turn.Length == 0) return; // no user boundary seen: not a proved current turn
        var timestamp = S(r, "timestamp");
        _activity = ConversationRules.Time(timestamp);
        if (S(r, "cwd").Length > 0) _cwd = S(r, "cwd");
        if (S(r, "model").Length > 0) _model = S(r, "model");
        foreach (var t in Array(P(r, "tools")))
        {
            var name = S(t, "name");
            if (!FirstSighting(S(t, "id"), timestamp)) continue;
            if (name is "TodoWrite" or "mcp__ccd_turn__update_plan")
            {
                if (Array(P(t, "items")).Any()) { _lineage.Clear(); _lineageLost = false; }
                ApplyPlan(t);
                if (start >= 0)
                {
                    if (_lineage.Count >= MaxLineage) _lineageLost = true;
                    else _lineage.Add(new() { Offset = start, Id = S(t, "id") });
                }
                else _lineageLost = true;
            }
            if (name is "Agent" or "Task")
            {
                var call = S(t, "id");
                _calls.Remove(call);
                _calls[call] = (new(call, _turn, S(t, "task_name"), S(t, "description"), S(t, "model"), "") { Role = S(t, "role") }, start);
                while (_calls.Count > MaxCalls) _calls.RemoveAt(0);
            }
        }
    }

    internal override WorkMonitorTrace ToTrace(DateTimeOffset now) =>
        new(_turn, _model, "", WorkStatus.Unknown, _activity, _plan.Select(i => new WorkMonitorStep(Safe(i.Content, 2000), Safe(i.Status, 60))).Take(100).ToArray(),
            _calls.Values.Select(c => c.Spawn).ToArray(), Limited, Damaged)
        { StartedAt = _started, QueuedAt = _queued, ProjectPath = _cwd, What = _what };

    internal override FoldSnapshot Snapshot() => new()
    {
        Turn = _turn, Model = _model, Activity = _activity, Started = _started, Queued = _queued, Cwd = _cwd, WhatOffset = _whatOffset,
        Plan = _lineage.Select(l => new PlanOffset { Offset = l.Offset, Id = l.Id }).ToList(), PlanLost = _lineageLost,
        Spawns = _calls.Values.Select(c => new SpawnSnapshot { Call = c.Spawn.Call, Turn = c.Spawn.Turn, Offset = c.Offset, Child = c.Spawn.Child,
            ResolvedModel = c.Spawn.ResolvedModel, State = c.Spawn.State, EndedAt = c.Spawn.EndedAt }).ToList()
    };

    private static JsonElement? Tool(string path, long offset, string id)
    {
        if (RecordReader.ReadAt(path, offset) is not { } raw || WorkMonitorParsing.ClaudeProjection(raw, true) is not { } record) return null;
        foreach (var t in Array(P(record, "tools"))) if (S(t, "id") == id) return t.Clone();
        return null;
    }

    internal override bool Restore(FoldSnapshot s, string path)
    {
        if (s.PlanLost) return false;
        _turn = s.Turn; _model = s.Model; _activity = s.Activity; _started = s.Started; _queued = s.Queued; _cwd = s.Cwd; _whatOffset = s.WhatOffset;
        if (s.WhatOffset >= 0)
        {
            if (RecordReader.ReadAt(path, s.WhatOffset) is not { } raw || WorkMonitorParsing.ClaudeProjection(raw, true) is not { } user || S(user, "type") != "user") return false;
            _what = S(user, "what");
        }
        foreach (var step in s.Plan)
        {
            if (Tool(path, step.Offset, step.Id) is not { } tool) return false;
            ApplyPlan(tool); _lineage.Add(new() { Offset = step.Offset, Id = step.Id });
        }
        foreach (var call in s.Spawns)
        {
            if (Tool(path, call.Offset, call.Call) is not { } tool) return false;
            _calls[call.Call] = (new(call.Call, call.Turn, S(tool, "task_name"), S(tool, "description"), S(tool, "model"), call.Child, call.State, call.ResolvedModel)
            { Role = S(tool, "role"), EndedAt = call.EndedAt }, call.Offset);
        }
        return true;
    }
}
