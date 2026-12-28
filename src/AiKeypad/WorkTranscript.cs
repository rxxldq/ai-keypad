using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

internal sealed class TraceCheckpoint
{
    public string Kind { get; set; } = "";
    // A checkpoint written by an older fold (no head facts, different plan rules) is ignored and rebuilt.
    internal const int CurrentVersion = 5; // 5: messages sent during a turn are kept; 4: states are language-neutral ids, so older checkpoints (Chinese status text) are rebuilt
    public int Version { get; set; }
    public TranscriptIdentity Identity { get; set; }
    public long Offset { get; set; }
    public long Length { get; set; }
    public long TailStart { get; set; }
    // Bytes before Offset when the checkpoint was written; a rewritten file no longer matches and is read again.
    public TranscriptAnchor? Anchor { get; set; }
    public bool Limited { get; set; }
    public int Damaged { get; set; }
    public DateTimeOffset Saved { get; set; }
    public FoldSnapshot State { get; set; } = new();
}

// Disk copy of the folds: ids, counters and record offsets only. Plan text, titles and commands stay in the transcripts.
internal sealed class TraceCheckpoints(string? file)
{
    private Dictionary<string, TraceCheckpoint>? _items;
    private bool _dirty;
    private long _lastSave = Environment.TickCount64;
    internal static string Key(string path, string kind) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kind + ":" + path.ToUpperInvariant())));
    private Dictionary<string, TraceCheckpoint> Items => _items ??= Load();
    private Dictionary<string, TraceCheckpoint> Load()
    {
        return WorkMonitorCache.Load(file, stream =>
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string, TraceCheckpoint>>(stream);
            if (entries is null || entries.Values.Any(c => c?.Version != TraceCheckpoint.CurrentVersion)) return null;
            var valid = new Dictionary<string, TraceCheckpoint>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                if (entry.Key.Length == 64 && Valid(entry.Value)) valid.TryAdd(entry.Key, entry.Value);
            return valid;
        }) ?? new(StringComparer.OrdinalIgnoreCase);
    }
    internal void InitializeCache() => _ = Items;
    // Valid JSON can still hold nulls where the fold expects values; such an entry is dropped, never restored.
    private static bool Valid(TraceCheckpoint? c) => c?.State is { } s && c.Kind is not null && c.Identity != default
        && s.Plan is not null && s.Plan.All(p => p is { Id: not null }) && s.Spawns is not null && s.Spawns.All(w => w is { Call: not null, Turn: not null, Child: not null, ResolvedModel: not null, State: not null })
        && s.Outputs is not null && s.Outputs.All(o => o.Value is not null)
        && s.Turn is not null && s.Model is not null && s.Effort is not null && s.Status is not null && s.Cwd is not null
        && s.HeadTurn is not null && s.HeadModel is not null && s.HeadEffort is not null;
    internal TraceCheckpoint? Get(string key) => Items.GetValueOrDefault(key);
    internal void Put(string key, TraceCheckpoint checkpoint) { checkpoint.Saved = DateTimeOffset.UtcNow; Items[key] = checkpoint; _dirty = true; }
    internal void Remove(string key) { if (Items.Remove(key)) _dirty = true; }
    internal void Save(bool force)
    {
        if (file is null || !_dirty || (!force && Environment.TickCount64 - _lastSave < 4000)) return;
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var compact = Items.OrderByDescending(p => p.Value.Saved).Take(MaxSessions * 2).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            using (var stream = File.Create(temporary)) JsonSerializer.Serialize(stream, compact);
            File.Move(temporary, file, overwrite: true);
            _items = compact; _dirty = false; _lastSave = Environment.TickCount64;
        }
        catch (Exception e) when (Failure(e)) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (Failure(e)) { }
        }
    }
}

// One transcript file folded forward. A recent file is folded from its first byte, once; an old one only over its tail.
// Appended bytes extend the fold; a replaced or shortened file starts over (or resumes from its checkpoint).
internal sealed class WorkTranscript(bool codex, bool progressOnly = false)
{
    private TraceFold? _fold;
    private TranscriptIdentity _identity;
    private TranscriptLines? _cursor;
    private long _tailStart;
    private long _foldOffset;
    private TranscriptAnchor? _anchor;
    private long _anchorOffset;
    internal long BytesRead { get; private set; }
    internal bool Full => _fold is not null && _tailStart == 0;

    internal WorkMonitorTrace Read(string path, bool full, TraceCheckpoints? store, DispatchScanner.SharedPass? dispatch, DateTimeOffset now, CancellationToken token, FileStream? opened = null)
    {
        using var own = opened is null ? SafeFiles.OpenLocal(path, ".jsonl") : null;
        var file = opened ?? own!;
        var identity = TranscriptIdentity.From(file);
        var key = TraceCheckpoints.Key(path, codex ? "codex" : "claude");
        if (_fold is null || _identity != identity || file.Length < _cursor!.Offset || !TranscriptAnchor.Holds(file, _anchorOffset, _anchor) || (full && _tailStart > 0)) Start(path, file, identity, full, store, key, token);
        // Dispatch evidence may trail the fold (it is only wanted in the detail view); the pass starts at the earlier of the two.
        var from = dispatch is { } d && d.Identity == identity ? Math.Min(d.From, _foldOffset) : _foldOffset;
        if (from < _cursor!.CompleteOffset) _cursor = new TranscriptLines(from);
        var fold = _fold!;
        BytesRead += _cursor.Read(file, (line, oversized) =>
        {
            var start = _cursor.CompleteOffset;
            if (dispatch is not null && start >= dispatch.From) dispatch.Line(line, oversized, start);
            if (start < _foldOffset) return;
            if (oversized) { fold.Oversized(); return; }
            if (line.IsEmpty || line.SequenceEqual("\r"u8)) return;
            if (!fold.Wants(line)) return;
            try
            {
                if (line.StartsWith("﻿"u8)) line = line[3..];
                var reader = new Utf8JsonReader(line);
                using var doc = JsonDocument.ParseValue(ref reader);
                if (reader.Read()) { fold.Gap(); fold.Damaged++; return; }
                fold.Consume(doc.RootElement, start);
            }
            catch (Exception e) when (Failure(e)) { fold.Gap(); fold.Damaged++; }
        }, token);
        _foldOffset = _cursor.CompleteOffset;
        dispatch?.Complete(file, _cursor, _cursor.Offset);
        _anchorOffset = _cursor.Offset; _anchor = TranscriptAnchor.Compute(file, _anchorOffset);
        if (store is not null)
            store.Put(key, new() { Kind = codex ? "codex" : "claude", Identity = identity, Offset = _foldOffset, Length = _cursor.Offset, TailStart = _tailStart,
                Limited = fold.Limited, Damaged = fold.Damaged, State = fold.Snapshot(), Version = TraceCheckpoint.CurrentVersion, Anchor = TranscriptAnchor.Compute(file, _foldOffset) });
        return fold.ToTrace(now);
    }

    private void Start(string path, FileStream file, TranscriptIdentity identity, bool full, TraceCheckpoints? store, string key, CancellationToken token)
    {
        _identity = identity;
        if (store?.Get(key) is { } saved && saved.Version == TraceCheckpoint.CurrentVersion && saved.Identity == identity && saved.Offset >= 0 && saved.Length >= saved.Offset && file.Length >= saved.Length && TranscriptAnchor.Holds(file, saved.Offset, saved.Anchor)
            && (saved.TailStart == 0 || !full))
        {
            var fold = CreateFold();
            fold.Limited = saved.Limited; fold.Damaged = saved.Damaged;
            var restored = false;
            try { restored = fold.Restore(saved.State, path); }
            catch (Exception e) when (Failure(e) || e is NullReferenceException or KeyNotFoundException) { }
            if (restored)
            {
                _fold = fold; _tailStart = saved.TailStart; _foldOffset = saved.Offset;
                _cursor = new TranscriptLines(saved.Offset, saved.TailStart > 0 && saved.Offset == saved.TailStart);
                return;
            }
            store.Remove(key);
        }
        _fold = CreateFold();
        _tailStart = full ? 0 : Math.Max(0, file.Length - MaxBytes);
        _foldOffset = _tailStart;
        _cursor = new TranscriptLines(_tailStart, _tailStart > 0);
        _fold.Limited = _tailStart > 0;
        if (codex && _tailStart > 0) ((CodexFold)_fold).Prime(WorkMonitorParsing.ReadCodexHead(path, token));
    }
    private TraceFold CreateFold() => codex ? new CodexFold(progressOnly) : new ClaudeFold(progressOnly);
}
