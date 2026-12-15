using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

internal sealed class DispatchScanner(string? cacheFile = null)
{
    private sealed record Checkpoint(TranscriptIdentity Identity, long Offset, long Length, DispatchEvidence[] Evidence, TranscriptAnchor? Anchor) { internal bool NeedsHeadings { get; init; } }
    // What reaches the disk: ids, times and record offsets. No heading, title or command text.
    private sealed record StoredEvidence(string Call, DateTimeOffset Time, string ThreadId, string Cwd, string Model, string TaskId, long Offset, string Project, string Phase);
    private sealed record StoredCheckpoint(TranscriptIdentity Identity, long Offset, long Length, StoredEvidence[] Evidence, TranscriptAnchor? Anchor);
    private sealed record StoredCache(int Version, Dictionary<string, StoredCheckpoint> Items);
    private static readonly JsonSerializerOptions CheckpointJson = new()
    { RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true };
    internal const int CacheVersion = 2;
    internal sealed class Session(TranscriptIdentity identity, long offset, IEnumerable<DispatchEvidence> evidence, TranscriptAnchor? anchor)
    {
        internal TranscriptAnchor? Anchor { get; set; } = anchor;
        internal TranscriptIdentity Identity { get; } = identity;
        internal TranscriptLines Cursor { get; set; } = new(offset);
        internal List<DispatchEvidence> Evidence { get; } = evidence.ToList();
    }

    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Checkpoint>? _saved;
    // The stamp a transcript had when Cached last verified it, and what was returned; dropped whenever the scanner changes that transcript's state.
    private readonly Dictionary<string, (string Stamp, IReadOnlyList<DispatchEvidence> Result)> _verified = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    internal long BytesRead { get; private set; }

    private static string KeyOf(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    // Evidence already proved for this file, without scanning it: an idle manager keeps the ownership it earned.
    internal IReadOnlyList<DispatchEvidence> Cached(string path, CancellationToken token = default)
    {
        _saved ??= Load(); var key = KeyOf(path);
        var stamp = LocalStamp.File(path);
        if (_verified.TryGetValue(key, out var verified) && LocalStamp.Same(verified.Stamp, stamp)) return verified.Result;
        using var file = SafeFiles.OpenLocal(path, ".jsonl");
        var identity = TranscriptIdentity.From(file);
        if (_sessions.TryGetValue(key, out var session))
        {
            if (session.Identity == identity && file.Length >= session.Cursor.Offset && TranscriptAnchor.Holds(file, session.Cursor.Offset, session.Anchor))
                return Verified(key, stamp, session.Evidence.ToArray());
            _sessions.Remove(key);
            _saved.Remove(key);
            _dirty = true;
            return Read(path, token);
        }
        if (!_saved.TryGetValue(key, out var saved) || saved.Identity != identity || file.Length < saved.Length || !TranscriptAnchor.Holds(file, saved.Offset, saved.Anchor)) return Verified(key, stamp, []);
        if (saved.NeedsHeadings) _saved[key] = saved = Hydrate(path, saved);
        return Verified(key, stamp, saved.Evidence);
    }
    private IReadOnlyList<DispatchEvidence> Verified(string key, string stamp, IReadOnlyList<DispatchEvidence> result)
    {
        if (stamp != "missing") _verified[key] = (stamp, result);
        return result;
    }

    private (string Key, Session Session) Attach(string path, FileStream file, TranscriptIdentity identity)
    {
        var key = KeyOf(path);
        _verified.Remove(key);
        if (!_sessions.TryGetValue(key, out var session) || session.Identity != identity || file.Length < session.Cursor.Offset || !TranscriptAnchor.Holds(file, session.Cursor.Offset, session.Anchor))
        {
            var saved = session is null ? _saved!.GetValueOrDefault(key) : null;
            if (saved is { NeedsHeadings: true }) _saved![key] = saved = Hydrate(path, saved);
            if (saved is null || saved.Identity != identity || saved.Offset < 0 || saved.Length < saved.Offset || file.Length < saved.Length || !TranscriptAnchor.Holds(file, saved.Offset, saved.Anchor))
                saved = new(identity, 0, file.Length, [], TranscriptAnchor.Compute(file, 0));
            if (_sessions.Count >= MaxSessions * 2) _sessions.Clear();
            _sessions[key] = session = new(identity, saved.Offset, saved.Evidence, saved.Anchor);
        }
        return (key, session);
    }

    private IReadOnlyList<DispatchEvidence> Commit(string key, Session session, TranscriptIdentity identity, long startingOffset, FileStream file)
    {
        _verified.Remove(key);
        session.Anchor = TranscriptAnchor.Compute(file, session.Cursor.Offset);
        if (session.Cursor.CompleteOffset != startingOffset || !_saved!.TryGetValue(key, out var prior)
            || prior.Identity != identity || prior.Offset != session.Cursor.CompleteOffset || prior.Length != session.Cursor.Offset)
        {
            _saved![key] = new(identity, session.Cursor.CompleteOffset, session.Cursor.Offset, session.Evidence.ToArray(), TranscriptAnchor.Compute(file, session.Cursor.CompleteOffset));
            _dirty = true;
        }
        return _saved![key].Evidence;
    }

    // Headings come back from the cards at their current content; a record that moved or vanished leaves the heading empty.
    private static Checkpoint Hydrate(string path, Checkpoint saved) => saved with
    {
        NeedsHeadings = false,
        Evidence = saved.Evidence.Select(e => e.Offset < 0 || RecordReader.ReadAt(path, e.Offset) is not { } record ? e
            : ReadEvidence(record, e.Offset).FirstOrDefault(r => r.Call == e.Call) is { } again ? e with { What = again.What } : e).ToArray()
    };

    private static void Consume(ReadOnlySpan<byte> line, bool oversized, Session session, long start)
    {
        if (oversized || line.IndexOf("\"tool_use\""u8) < 0
            || (line.IndexOf("codex"u8) < 0 && line.IndexOf("route-task"u8) < 0
                && line.IndexOf("Codex"u8) < 0 && line.IndexOf("CODEX"u8) < 0)) return;
        AddEvidence(line, session.Evidence, start);
    }

    internal IReadOnlyList<DispatchEvidence> Read(string path, CancellationToken token)
    {
        _saved ??= Load();
        using var file = SafeFiles.OpenLocal(path, ".jsonl");
        var identity = TranscriptIdentity.From(file);
        var (key, session) = Attach(path, file, identity);
        var priority = Thread.CurrentThread.Priority;
        var startingOffset = session.Cursor.CompleteOffset;
        try
        {
            if (priority > ThreadPriority.BelowNormal) Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            BytesRead += session.Cursor.Read(file, (line, oversized) => Consume(line, oversized, session, session.Cursor.CompleteOffset), token);
        }
        finally { Thread.CurrentThread.Priority = priority; }
        return Commit(key, session, identity, startingOffset, file);
    }

    // Lets the checkpoint scan of the same file feed this scanner, so one read serves both.
    internal sealed class SharedPass
    {
        private readonly DispatchScanner _owner; private readonly string _key; private readonly Session _session; private readonly TranscriptIdentity _identity; private readonly long _starting;
        internal SharedPass(DispatchScanner owner, string key, Session session, TranscriptIdentity identity)
        { _owner = owner; _key = key; _session = session; _identity = identity; _starting = session.Cursor.CompleteOffset; From = _starting; }
        internal long From { get; }
        internal TranscriptIdentity Identity => _identity;
        internal void Line(ReadOnlySpan<byte> line, bool oversized, long start) => Consume(line, oversized, _session, start);
        // The fold's own cursor, with its buffered unterminated record, becomes the session's cursor: the next independent
        // scan of this file continues from the same byte and never reads that partial record a second time.
        internal void Complete(FileStream file, TranscriptLines cursor, long endOffset)
        {
            _session.Cursor = cursor;
            _session.Anchor = TranscriptAnchor.Compute(file, cursor.Offset);
            _owner.CommitShared(_key, _session, _identity, _starting, endOffset, TranscriptAnchor.Compute(file, cursor.CompleteOffset));
        }
    }
    private void CommitShared(string key, Session session, TranscriptIdentity identity, long starting, long end, TranscriptAnchor anchor)
    {
        _verified.Remove(key);
        if (session.Cursor.CompleteOffset == starting && _saved!.ContainsKey(key)) return;
        _saved![key] = new(identity, session.Cursor.CompleteOffset, Math.Max(end, session.Cursor.CompleteOffset), session.Evidence.ToArray(), anchor);
        _dirty = true;
    }
    internal SharedPass? Begin(string path)
    {
        _saved ??= Load();
        using var file = SafeFiles.OpenLocal(path, ".jsonl");
        var identity = TranscriptIdentity.From(file);
        var (key, session) = Attach(path, file, identity);
        return new SharedPass(this, key, session, identity);
    }

    private static void AddEvidence(ReadOnlySpan<byte> line, List<DispatchEvidence> evidence, long start)
    {
        try
        {
            if (line.StartsWith("\uFEFF"u8)) line = line[3..];
            var reader = new Utf8JsonReader(line);
            using var doc = JsonDocument.ParseValue(ref reader);
            foreach (var dispatch in ReadEvidence(doc.RootElement, start))
            {
                // The same tool_use id counts once, even when a replayed copy carries another time.
                if (evidence.Any(e => e.Call == dispatch.Call)) continue;
                evidence.Add(dispatch);
                if (evidence.Count > 200) evidence.RemoveAt(0);
            }
        }
        catch (Exception e) when (Failure(e)) { }
    }

    private static List<DispatchEvidence> ReadEvidence(JsonElement root, long start)
    {
        var found = new List<DispatchEvidence>();
        if (S(root, "type") != "assistant") return found;
        var time = ConversationRules.Time(S(root, "timestamp"));
        foreach (var tool in Array(P(P(root, "message"), "content")))
        {
            if (S(tool, "type") != "tool_use") continue;
            var name = S(tool, "name");
            if (!name.Contains("Bash", StringComparison.OrdinalIgnoreCase) && !name.Contains("PowerShell", StringComparison.OrdinalIgnoreCase)) continue;
            var dispatch = DispatchReader.Parse(S(P(tool, "input"), "command"), S(root, "cwd"), S(tool, "id"), time);
            if (dispatch is not null) found.Add(dispatch with { Offset = start });
        }
        return found;
    }

    private Dictionary<string, Checkpoint> Load()
    {
        return WorkMonitorCache.Load(cacheFile, file =>
        {
            using var doc = JsonDocument.Parse(file);
            var root = doc.RootElement;
            var version = P(root, "Version");
            var items = P(root, "Items");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var value) || value != CacheVersion ||
                items.ValueKind != JsonValueKind.Object) return null;
            var valid = new Dictionary<string, Checkpoint>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.EnumerateObject())
            {
                if (item.Name.Length != 64) continue;
                try
                {
                    var entry = item.Value.Deserialize<StoredCheckpoint>(CheckpointJson);
                    if (entry?.Evidence is not { Length: <= 200 } list || list.Any(e => e is null)) continue;
                    var evidence = list.Select(e => new DispatchEvidence(e.Call, e.Time, e.ThreadId, e.Cwd, e.Model, e.TaskId, "")
                    { Offset = e.Offset, Project = e.Project, Phase = e.Phase }).ToArray();
                    valid.TryAdd(item.Name, new(entry.Identity, entry.Offset, entry.Length, evidence, entry.Anchor) { NeedsHeadings = true });
                }
                catch (JsonException) { } // The remaining transcripts can still resume from their checkpoints.
            }
            return valid;
        }) ?? new(StringComparer.OrdinalIgnoreCase);
    }

    internal void InitializeCache() => _saved ??= Load();

    internal void Save()
    {
        if (cacheFile is null || _saved is null || !_dirty) return;
        var temporary = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            var compact = _saved.OrderByDescending(p => p.Value.Evidence.LastOrDefault()?.Time)
                .Take(MaxSessions * 2).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var stored = new StoredCache(CacheVersion, compact.ToDictionary(p => p.Key, p => new StoredCheckpoint(p.Value.Identity, p.Value.Offset, p.Value.Length,
                p.Value.Evidence.Select(e => new StoredEvidence(e.Call, e.Time, e.ThreadId, e.Cwd, e.Model, e.TaskId, e.Offset, e.Project, e.Phase)).ToArray(), p.Value.Anchor), StringComparer.OrdinalIgnoreCase));
            using (var file = File.Create(temporary)) JsonSerializer.Serialize(file, stored);
            File.Move(temporary, cacheFile, overwrite: true);
            _saved = compact;
            _dirty = false;
        }
        catch (Exception e) when (Failure(e)) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (Failure(e)) { }
        }
    }
}
