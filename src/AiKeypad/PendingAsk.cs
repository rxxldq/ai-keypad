using System.Text;
using System.Text.Json;

namespace AiKeypad;

internal enum AskKind { Choice, Open, Approval }

internal sealed record PendingAsk(string CallId, AskKind Kind, int QuestionCount);

internal sealed class AskFold
{
    private string? _call;
    private int _questions;
    private long _assistantOffset;
    private bool _open;
    internal bool ClearedOrphan { get; private set; }
    internal bool HasCall => _call is not null;

    internal PendingAsk? Pending(ConversationStatus status) =>
        _call is { } call ? new(call, AskKind.Choice, _questions) :
        status == ConversationStatus.Completed && _open
            ? new(_assistantOffset.ToString(System.Globalization.CultureInfo.InvariantCulture), AskKind.Open, 1)
            : null;

    internal void Skip() => _open = false;

    internal void EndAsk(bool keepOpen)
    {
        ClearedOrphan |= HasCall;
        _call = null;
        _questions = 0;
        if (!keepOpen) _open = false;
    }

    internal void Consume(JsonElement root, TargetApp app, long offset)
    {
        var type = S(root, "type");
        if (app == TargetApp.Codex)
        {
            if (type != "response_item" || !root.TryGetProperty("payload", out var payload)) return;
            switch (S(payload, "type"))
            {
                case "function_call" when S(payload, "name") is "request_user_input" or "request_user_input_async":
                    var arguments = S(payload, "arguments");
                    if (arguments is null) Call(S(payload, "call_id"), payload);
                    else
                    {
                        try { using var doc = JsonDocument.Parse(arguments); Call(S(payload, "call_id"), doc.RootElement); }
                        catch (JsonException) { Call(S(payload, "call_id"), default); }
                    }
                    break;
                case "function_call_output": Result(S(payload, "call_id")); break;
                case "message" when S(payload, "role") == "assistant":
                    Assistant(MessageText(payload, "output_text"), offset);
                    break;
                case "message" when S(payload, "role") == "user" && S(payload, "phase") is null:
                    var text = MessageText(payload, "input_text");
                    if (text is not null && !text.StartsWith("<environment_context>", StringComparison.Ordinal)) EndAsk(keepOpen: false);
                    break;
            }
            return;
        }

        if (type is "turn_aborted" or "task_complete" or "session_end" or "session_ended")
        {
            EndAsk(keepOpen: type == "task_complete");
            return;
        }
        if (type is not ("assistant" or "user") || !root.TryGetProperty("message", out var message)) return;
        if (root.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return;
        var content = Items(message, "content");
        if (type == "assistant")
        {
            if (content.Any(item => S(item, "type") == "tool_use")) ClearedOrphan = false;
            Assistant(MessageText(message, "text"), offset);
            foreach (var item in content)
                if (S(item, "type") == "tool_use" &&
                    S(item, "name") == (app == TargetApp.Nimbalyst ? "mcp__nimbalyst__AskUserQuestion" : "AskUserQuestion"))
                    Call(S(item, "id"), item.TryGetProperty("input", out var input) ? input : default);
        }
        else
        {
            var hasToolResult = false;
            foreach (var item in content)
                if (S(item, "type") == "tool_result")
                {
                    hasToolResult = true;
                    Result(S(item, "tool_use_id"));
                }
            if (!hasToolResult && MessageText(message, "text") is not null) EndAsk(keepOpen: false);
        }
    }

    private void Call(string? id, JsonElement input)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        ClearedOrphan = false;
        _call = id;
        _questions = Items(input, "questions").Count(q =>
            (S(q, "question") ?? S(q, "title"))?.EnumerateRunes().Any(r =>
                !Rune.IsWhiteSpace(r) && Rune.GetUnicodeCategory(r) is not (System.Globalization.UnicodeCategory.Control or
                    System.Globalization.UnicodeCategory.Format)) == true);
    }

    private void Result(string? id)
    {
        if (_call is null || id != _call) return;
        _call = null;
        _questions = 0;
    }

    private void Assistant(string? text, long offset)
    {
        if (text is not null) ClearedOrphan = false;
        _assistantOffset = offset;
        _open = EndsWithQuestion(text);
    }

    internal static bool EndsWithQuestion(string? text)
    {
        if (text is null) return false;
        var lines = new Queue<string>(3);
        char fence = '\0';
        var fenceLength = 0;
        var quoted = false;
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) { quoted = false; continue; }
            quoted |= trimmed.StartsWith('>');
            var marker = trimmed[0];
            var count = marker is '\u0060' or '~' ? trimmed.TakeWhile(c => c == marker).Count() : 0;
            var fenced = fence != '\0' || count >= 3;
            if (count >= 3 && fence == '\0') { fence = marker; fenceLength = count; }
            else if (marker == fence && count >= fenceLength && trimmed[count..].Trim().Length == 0) fence = '\0';
            if (lines.Count == 3) lines.Dequeue();
            lines.Enqueue(fenced || line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t') ||
                quoted ? "" : trimmed);
        }
        foreach (var line in lines.Reverse())
        {
            if (!line.EndsWith('?') && !line.EndsWith('？')) continue;
            var start = line.AsSpan(0, line.Length - 1).LastIndexOfAny(".。!！?？");
            if (line.AsSpan(start + 1, line.Length - start - 2).Trim().Length > 0) return true;
        }
        return false;
    }

    private static string? MessageText(JsonElement message, string blockType)
    {
        if (S(message, "content") is { } simple) return simple;
        var parts = Items(message, "content").Where(b => S(b, "type") == blockType).Select(b => S(b, "text")).OfType<string>().ToArray();
        return parts.Length == 0 ? null : string.Join("\n", parts);
    }

    private static string? S(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static JsonElement[] Items(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToArray() : [];
}

// Resolve a provider session UUID only when exactly one local project has that transcript.
internal sealed class AskTranscripts(string? projects, TargetApp provider)
{
    private readonly RolloutStatusReader _reader = new();
    private string[] _directories = [], _paths = [];
    private bool _hasUnresolved;
    private bool _enabled;

    internal string Stamp()
    {
        if (!_enabled || projects is null) return "";
        try
        {
            var root = SafeFiles.FinalDirectory(projects);
            _directories = root is null ? [] : Directory.EnumerateDirectories(root)
                .Where(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0).Take(401).ToArray();
            return string.Join("|", _paths.Select(p => p + LocalStamp.File(p))) +
                string.Join("|", _directories.Select(p => p + (_hasUnresolved ? Directory.GetLastWriteTimeUtc(p).Ticks : 0)));
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { _directories = []; return "|"; }
    }

    internal IReadOnlyList<Conversation> Attach(IEnumerable<Conversation> items, IReadOnlyDictionary<string, string?> sessions)
    {
        var result = items.OrderByDescending(c => c.Activity).ToArray();
        if (projects is null) return result;
        _enabled = sessions.Values.Any(id => Guid.TryParseExact(id, "D", out _));
        if (_enabled && _directories.Length == 0) _ = Stamp();
        var paths = new List<string>();
        _hasUnresolved = false;
        for (var i = 0; i < Math.Min(12, result.Length); i++)
        {
            var c = result[i];
            if (!Guid.TryParseExact(sessions.GetValueOrDefault(c.Id), "D", out var id)) continue;
            try
            {
                var matches = _directories.Length > 400 ? [] : _directories.Select(d => Path.Combine(d, id + ".jsonl"))
                    .Where(p => LocalStamp.File(p) != "missing").Take(2).ToArray();
                if (matches.Length != 1) { _hasUnresolved = true; continue; }
                var path = matches[0]; paths.Add(path);
                _reader.Read(path, provider);
                var status = _reader.ResolveHostWaiting(path, c.Status);
                result[i] = c with { Status = status, HostStillWaiting = status != c.Status,
                    RecordedAsk = _reader.Pending(path, status) };
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { _hasUnresolved = true; }
        }
        _paths = [.. paths];
        _reader.Retain(_paths);
        return result;
    }
}
