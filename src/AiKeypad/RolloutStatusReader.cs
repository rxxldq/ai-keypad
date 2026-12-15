using System.Runtime.InteropServices;
using System.Text.Json;

namespace AiKeypad;

// Adapted from CodexMicro.Core/Status/CodexRolloutStatusReader.cs.
// Incremental byte cursor; partial last records wait for a newline. Message bodies are never retained.
internal sealed class RolloutStatusReader
{
    private const int MaximumLineBytes = 256 * 1024;
    internal sealed class Cursor
    {
        internal long Offset;
        internal string? Stamp;   // taken before the file was opened
        internal TranscriptAnchor? Anchor;
        internal TranscriptIdentity Identity;
        internal readonly AskFold Asks = new();
        internal long Record;
        internal readonly List<byte> Partial = [];
        internal bool Oversized;
        internal string? Turn;
        internal bool Terminal;
        internal ConversationStatus Status = ConversationStatus.Idle;
        internal DateTimeOffset? CompletedAt;
    }
    private readonly Dictionary<string, Cursor> _cursors = new(StringComparer.OrdinalIgnoreCase);
    internal void Retain(IEnumerable<string> paths)
    {
        foreach (var old in _cursors.Keys.Except(paths, StringComparer.OrdinalIgnoreCase).ToArray()) _cursors.Remove(old);
    }
    internal (ConversationStatus Status, DateTimeOffset? CompletedAt) Read(string? path, TargetApp? provider = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return (ConversationStatus.Idle, null);
        var stamp = LocalStamp.File(path);
        var app = provider ?? TargetApp.Codex;
        if (_cursors.TryGetValue(path, out var known) && LocalStamp.Same(known.Stamp, stamp)) return Status(known);
        using var file = SafeFiles.OpenLocal(path, ".jsonl");
        var identity = TranscriptIdentity.From(file);
        if (!_cursors.TryGetValue(path, out var c) || file.Length < c.Offset || c.Identity != identity || !TranscriptAnchor.Holds(file, c.Offset, c.Anchor))
            _cursors[path] = c = new() { Identity = identity };
        file.Position = c.Offset;
        var initial = c.Offset == 0;
        var buffer = new byte[32 * 1024];
        var end = file.Length;
        while (c.Offset < end)
        {
            var count = file.Read(buffer, 0, (int)Math.Min(buffer.Length, end - c.Offset));
            if (count == 0) break;
            c.Offset += count;
            ConsumeChunk(c, buffer.AsSpan(0, count), app, initial);
        }
        c.Anchor = TranscriptAnchor.Compute(file, c.Offset);
        c.Stamp = stamp;
        return Status(c);
    }

    private static void ConsumeChunk(Cursor c, ReadOnlySpan<byte> chunk, TargetApp app, bool initial)
    {
        while (!chunk.IsEmpty)
        {
            var newline = chunk.IndexOf((byte)'\n');
            var fragment = newline >= 0 ? chunk[..newline] : chunk;
            if (!c.Oversized && fragment.Length > MaximumLineBytes - c.Partial.Count)
            {
                CollectionsMarshal.AsSpan(c.Partial).Clear();
                c.Partial.Clear();
                c.Oversized = true;
            }
            if (newline >= 0 && !c.Oversized && c.Partial.Count == 0)
                Consume(c, fragment, app, initial);
            else if (!c.Oversized)
            {
                var previous = c.Partial.Count;
                CollectionsMarshal.SetCount(c.Partial, previous + fragment.Length);
                fragment.CopyTo(CollectionsMarshal.AsSpan(c.Partial)[previous..]);
                if (newline >= 0) Consume(c, CollectionsMarshal.AsSpan(c.Partial), app, initial);
            }
            if (newline < 0) break;
            if (c.Oversized) c.Asks.Skip();
            CollectionsMarshal.AsSpan(c.Partial).Clear();
            c.Partial.Clear();
            c.Oversized = false;
            chunk = chunk[(newline + 1)..];
        }
    }
    private static (ConversationStatus, DateTimeOffset?) Status(Cursor c) =>
        c.Asks.HasCall ? (ConversationStatus.Waiting, null) : (c.Status, c.CompletedAt);

    internal PendingAsk? Pending(string path, ConversationStatus status) =>
        _cursors.TryGetValue(path, out var cursor) ? cursor.Asks.Pending(status) : null;

    internal ConversationStatus ResolveHostWaiting(string path, ConversationStatus status) =>
        status == ConversationStatus.Waiting && _cursors.TryGetValue(path, out var c) && c.Asks.ClearedOrphan
            ? ConversationStatus.Idle : status;

    private static bool MightMatter(ReadOnlySpan<byte> line, TargetApp app) =>
        // Quoted values are independent of the spacing around ':' and escaped values take the full path.
        line.Contains((byte)'\\') || line.IndexOf("\"session_end\""u8) >= 0 || line.IndexOf("\"session_ended\""u8) >= 0 ||
        (app == TargetApp.Codex
            ? line.IndexOf("\"event_msg\""u8) >= 0 && (line.IndexOf("\"task_started\""u8) >= 0 ||
                line.IndexOf("\"task_complete\""u8) >= 0 || line.IndexOf("\"turn_aborted\""u8) >= 0 ||
                line.IndexOf("\"error\""u8) >= 0 || line.IndexOf("\"stream_error\""u8) >= 0 || line.IndexOf("\"user_message\""u8) >= 0) ||
              line.IndexOf("\"response_item\""u8) >= 0 && (line.IndexOf("\"message\""u8) >= 0 ||
                line.IndexOf("\"function_call_output\""u8) >= 0 || line.IndexOf("\"request_user_input\""u8) >= 0 ||
                line.IndexOf("\"request_user_input_async\""u8) >= 0)
            : line.IndexOf("\"assistant\""u8) >= 0 || line.IndexOf("\"user\""u8) >= 0 ||
              line.IndexOf("\"task_complete\""u8) >= 0 || line.IndexOf("\"turn_aborted\""u8) >= 0);

    private static void Consume(Cursor c, ReadOnlySpan<byte> line, TargetApp app, bool initial)
    {
        c.Record++;
        if (line.StartsWith("\uFEFF"u8)) line = line[3..];
        line = line.Trim(" \t\r"u8);
        if (line.IsEmpty) return;
        try
        {
            var reader = new Utf8JsonReader(line);
            if (initial && !MightMatter(line, app))
            {
                // Validate skipped records without materializing a JSON document.
                while (reader.Read()) { }
                return;
            }
            reader.Read();
            using var doc = JsonDocument.ParseValue(ref reader);
            _ = reader.Read(); // Reject trailing JSON or garbage as before.
            var root = doc.RootElement;
            c.Asks.Consume(root, app, c.Record);
            if (app != TargetApp.Codex) return;
            var outer = ConversationRules.String(root, "type");
            if (outer is "session_end" or "session_ended")
            {
                c.Asks.EndAsk(keepOpen: false);
                c.Status = ConversationStatus.Idle;
                c.CompletedAt = null;
                return;
            }
            if (outer != "event_msg" || !root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return;
            var type = ConversationRules.String(p, "type"); var turn = ConversationRules.String(p, "turn_id");
            if (type == "task_started")
            {
                if (turn is not null && c.Turn == turn && c.Terminal) return;
                c.Turn = turn; c.Terminal = false; c.Status = ConversationStatus.Running; c.CompletedAt = null;
            }
            else if (type is "task_complete" or "turn_aborted" or "session_end" or "session_ended")
            {
                if (turn is not null && c.Turn is not null && turn != c.Turn) return;
                var failed = p.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                c.Asks.EndAsk(keepOpen: !failed && type == "task_complete");
                c.Status = failed ? ConversationStatus.Error : type == "task_complete" ? ConversationStatus.Completed : ConversationStatus.Idle;
                c.CompletedAt = c.Status == ConversationStatus.Completed ? ConversationRules.Time(ConversationRules.String(root, "timestamp")) : null;
                c.Terminal = true; c.Turn = turn ?? c.Turn;
            }
            else if (type == "user_message" && ConversationRules.String(p, "message") is not null)
            {
                c.Asks.EndAsk(keepOpen: false);
            }
            else if (type is "error" or "stream_error")
            {
                if ((c.Terminal && turn is not null) || (turn is not null && c.Turn is not null && turn != c.Turn)) return;
                c.Status = ConversationStatus.Error; c.CompletedAt = null;
            }
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
    }
}
