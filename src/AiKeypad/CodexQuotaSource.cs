using System.Text.Json;
using static AiKeypad.WorkMonitorJson;

namespace AiKeypad;

internal sealed class CodexQuotaSource(string database, string sessions)
{
    private readonly StampedSource<string[]> _recent = new();
    private readonly CodexQuotaTail _primary = new();
    private QuotaAccount? _lastRead;
    private bool _searchedHistory;

    internal QuotaAccount? Read(CancellationToken token)
    {
        try
        {
            var local = SafeFiles.LocalDatabase(database);
            var paths = _recent.Read(LocalStamp.Database(local), () => RecentPaths(local)) ?? [];
            if (paths.Length == 0) return _lastRead;
            var account = _primary.Read(sessions, paths[0], token);
            if (account is not null) return _lastRead = account;
            if (_lastRead is not null || _searchedHistory) return _lastRead;
            var fallback = new CodexQuotaTail();
            foreach (var path in paths.Skip(1))
                if (fallback.Read(sessions, path, token) is { } found) return _lastRead = found;
            _searchedHistory = true;
            return null;
        }
        catch (Exception e) when (Failure(e)) { return _lastRead; }
    }

    private static string[] RecentPaths(string database)
    {
        using var db = new LocalSqlite(database);
        return db.Query("SELECT rollout_path FROM threads ORDER BY recency_at_ms DESC, id DESC LIMIT 5")
            .Select(row => row.GetValueOrDefault("rollout_path") ?? "").ToArray();
    }

}

internal sealed class CodexQuotaTail
{
    private string? _path, _stamp;
    private TranscriptLines? _lines;
    private TranscriptAnchor? _anchor;
    private TranscriptIdentity _identity;
    private QuotaAccount? _latest;

    internal QuotaAccount? Read(string sessions, string path, CancellationToken token)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) { Reset(); return null; }
            using var file = SafeFiles.OpenUnder(sessions, path, ".jsonl");
            if (file is null) { Reset(); return null; }
            var stamp = LocalStamp.Opened(file);
            if (_path == path && _stamp == stamp) return _latest;
            var identity = TranscriptIdentity.From(file);
            var end = file.Length;
            var start = Math.Max(0, end - MaxBytes);
            if (_path != path || _lines is null || identity != _identity || _lines.Offset < start ||
                !TranscriptAnchor.Holds(file, _lines.Offset, _anchor))
            {
                _latest = null;
                var skipFirst = false;
                if (start > 0)
                {
                    file.Position = start - 1;
                    skipFirst = file.ReadByte() != '\n';
                }
                _lines = new(start, skipFirst);
            }
            _path = path;
            _identity = identity;
            _lines.Read(file, Consume, token, end);
            _anchor = TranscriptAnchor.Compute(file, _lines.Offset);
            _stamp = stamp;
            return _latest;
        }
        catch (Exception e) when (Failure(e)) { Reset(); return null; }
    }

    private void Consume(ReadOnlySpan<byte> line, bool oversized)
    {
        if (oversized || line.IndexOf("rate_limits"u8) < 0) return;
        try
        {
            if (line.StartsWith("\uFEFF"u8)) line = line[3..];
            var reader = new Utf8JsonReader(line);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (reader.Read()) return;
            var root = doc.RootElement;
            var payload = P(root, "payload");
            var limits = P(payload, "rate_limits");
            if (S(root, "type") != "event_msg" || S(payload, "type") != "token_count" || S(limits, "limit_id") != "codex" ||
                !DateTimeOffset.TryParse(S(root, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var time) || time < _latest?.UpdatedAt) return;
            if (QuotaService.IsApiAccount(limits) || QuotaService.IsApiAccount(payload))
            {
                _latest = QuotaService.Unknown(TargetApp.Codex) with { UpdatedAt = time, IsApi = true };
                return;
            }
            (double? Used, DateTimeOffset? Reset) five = default, week = default;
            foreach (var window in new[] { P(limits, "primary"), P(limits, "secondary") })
            {
                var minutes = P(window, "window_minutes");
                if (minutes.ValueKind != JsonValueKind.Number || !minutes.TryGetInt32(out var size)) continue;
                if (size == 300) five = QuotaService.ReadWindow(window, "used_percent");
                if (size == 10080) week = QuotaService.ReadWindow(window, "used_percent");
            }
            if (five.Used is not null || week.Used is not null)
                _latest = new(TargetApp.Codex, 100 - five.Used, 100 - week.Used, five.Reset, week.Reset, time, false, null);
        }
        catch (JsonException) { }
    }

    private void Reset()
    {
        _path = _stamp = null;
        _lines = null;
        _latest = null;
    }
}
