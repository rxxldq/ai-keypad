using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace AiKeypad;

public sealed record QuotaAccount(TargetApp App, double? FiveHourRemaining, double? WeeklyRemaining,
    DateTimeOffset? FiveHourResets, DateTimeOffset? WeeklyResets, DateTimeOffset? UpdatedAt, bool Stale, int? AgeMinutes)
{
    internal bool IsApi { get; init; }
    internal bool NeedsSignIn { get; init; }
}
public sealed record QuotaSnapshot(ImmutableArray<QuotaAccount> Accounts, string? Notice);
internal sealed record QuotaRefreshResult(QuotaSnapshot Snapshot, bool JustUpdated)
{
    internal string Status(IReadOnlyList<AppDefinition> apps)
    {
        var failures = new List<string>();
        foreach (var app in apps.Where(app => app.Has(AppCapability.Quota)))
        {
            var account = Snapshot.Accounts.FirstOrDefault(a => a.App == app.Id);
            if (account is { Stale: false } && (account.FiveHourRemaining is not null || account.WeeklyRemaining is not null))
                continue;
            failures.Add(app.Id == TargetApp.Claude && account?.NeedsSignIn == true
                ? Loc.Get("quota.refreshClaudeSignIn") : Loc.Format("quota.refreshAppFailed", app.DisplayName));
        }
        return failures.Count > 0 ? string.Join(Environment.NewLine, failures)
            : Loc.Get(JustUpdated ? "quota.justUpdated" : "quota.updated");
    }
}
public interface IQuotaRefreshRunner { Task<bool> RunAsync(bool manual, CancellationToken cancellationToken); }
public sealed class NodeQuotaRefreshRunner(Func<bool, ProcessStartInfo> startInfo) : IQuotaRefreshRunner
{
    internal int LastProcessId { get; private set; }
    public const string Script = """
        require(process.argv[1]).snapshot({
          minAgeSeconds: Number(process.argv[2]),
          renew: (exe, directory, now, options) => {
            try {
              const env = { ...process.env };
              for (const key of ['CLAUDECODE', 'ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'CLAUDE_CODE_OAUTH_TOKEN']) delete env[key];
              require('node:child_process').spawnSync(exe, ['auth', 'status', '--json'], {
                windowsHide: true, stdio: 'ignore', timeout: 10000, cwd: require('node:os').tmpdir(), env
              });
            } catch {}
            return { renewal: 'auth-status' };
          }
        }).then(()=>process.exit(0),()=>process.exit(1))
        """;
    public static ProcessStartInfo CreateStartInfo(string scriptPath, bool manual)
    {
        var start = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(Script); start.ArgumentList.Add("--"); start.ArgumentList.Add(scriptPath);
        start.ArgumentList.Add(manual ? "30" : "240");
        return start;
    }
    public async Task<bool> RunAsync(bool manual, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = new Process { StartInfo = startInfo(manual) };
        try
        {
            if (!process.Start()) return false;
            LastProcessId = process.Id;
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return false;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
public sealed class QuotaService(string snapshotPath, IQuotaRefreshRunner? runner, Func<DateTimeOffset>? clock = null)
{
    internal CodexQuotaSource? Codex { get; init; }
    internal string? ClaudePath { get; init; }
    private readonly StampedSource<QuotaAccount> _claude = new();
    internal Func<TargetApp, bool>? IncludesApp { get; init; }
    private bool Includes(TargetApp app) => IncludesApp?.Invoke(app) != false;
    internal static QuotaService CreateDefault(PanelSettings settings, bool allowRefresh = true, Func<TargetApp, bool>? includesApp = null)
    {
        var codex = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var script = settings.QuotaRefreshScript;
        return new(settings.QuotaSnapshotPath, allowRefresh && !string.IsNullOrWhiteSpace(script)
            ? new NodeQuotaRefreshRunner(manual => NodeQuotaRefreshRunner.CreateStartInfo(SafeFiles.LocalFile(script), manual)) : null)
        {
            Codex = new(Path.Combine(codex, "state_5.sqlite"), Path.Combine(codex, "sessions")),
            ClaudePath = Path.Combine(AppPaths.Root, ClaudeStatusline.QuotaFile),
            IncludesApp = includesApp
        };
    }
    private readonly SemaphoreSlim _gate = new(1);
    private readonly object _refreshSync = new();
    private readonly StampedSource<QuotaAccount[]> _input = new();
    internal ReadMetrics? Metrics { get; set; }
    private DateTimeOffset? _lastRefresh;
    private DateTimeOffset? _nextReset;
    private Task<QuotaRefreshResult>? _refresh;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private QuotaSnapshot _snapshot = new([], null);
    public QuotaSnapshot Current => Volatile.Read(ref _snapshot);
    // Events run on a worker thread; a UI must dispatch them to its own context.
    public event Action<QuotaSnapshot>? Changed;
    public async Task<QuotaSnapshot> RefreshAsync(CancellationToken cancellationToken = default) =>
        (await Refresh(false, cancellationToken).ConfigureAwait(false)).Snapshot;

    internal Task<QuotaRefreshResult> RefreshNowAsync(CancellationToken token) => Refresh(true, token);

    internal Task<QuotaSnapshot> PollAsync(TimeSpan interval, CancellationToken refreshToken, CancellationToken readToken)
    {
        lock (_refreshSync)
        {
            var now = _clock();
            if (runner is not null && (_lastRefresh is null || now - _lastRefresh >= interval || _nextReset <= now))
                return RefreshAsync(refreshToken);
        }
        return ReadAsync(readToken);
    }

    private Task<QuotaRefreshResult> Refresh(bool manual, CancellationToken token)
    {
        lock (_refreshSync)
        {
            if (_refresh is { IsCompleted: false }) return _refresh;
            var now = _clock();
            var age = now - _lastRefresh;
            var enabled = runner is not null && (Includes(TargetApp.Claude) || Includes(TargetApp.Codex));
            if (!enabled || age < TimeSpan.FromSeconds(manual ? 30 : 60))
                return Task.Run(() => RefreshCoreAsync(null, manual, enabled && age < TimeSpan.FromSeconds(30), token), token);
            _lastRefresh = now;
            return _refresh = Task.Run(() => RefreshCoreAsync(runner, manual, false, token), token);
        }
    }

    private async Task<QuotaRefreshResult> RefreshCoreAsync(IQuotaRefreshRunner? refresh, bool manual, bool justUpdated, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var previous = Current;
            bool? success = null;
            if (refresh is not null)
            {
                try { success = await refresh.RunAsync(manual, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested) { success = false; }
            }
            var readAt = _clock();
            var snapshot = Publish(ReadCached(readAt, token, !manual && success == false ? Loc.Get("quota.refreshFailed") : null));
            var recentAndUnchanged = snapshot.Accounts.Length > 0 && snapshot.Accounts.All(account =>
                account.UpdatedAt is { } updated && updated <= readAt && readAt - updated < TimeSpan.FromSeconds(30) &&
                previous.Accounts.Any(old => old.App == account.App && old.UpdatedAt == updated));
            return new(snapshot, recentAndUnchanged || justUpdated);
        }
        finally { _gate.Release(); }
    }
    public Task<QuotaSnapshot> ReadAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return Publish(ReadCached(_clock(), cancellationToken)); }
        finally { _gate.Release(); }
    }, cancellationToken);
    private QuotaSnapshot ReadCached(DateTimeOffset now, CancellationToken token, string? notice = null)
    {
        if (!Includes(TargetApp.Claude) && !Includes(TargetApp.Codex)) return new([], null);
        using var timing = Metrics?.Track("quota.snapshot");
        QuotaAccount[] accounts = [Unknown(TargetApp.Claude), Unknown(TargetApp.Codex)];
        if (!string.IsNullOrWhiteSpace(snapshotPath))
        {
            try
            {
                using var snapshot = SafeFiles.OpenLocal(snapshotPath, ".json");
                accounts = _input.Read(LocalStamp.Opened(snapshot), () =>
                {
                    using var doc = WorkMonitorJson.Metadata(snapshot);
                    return ParseAccounts(doc.RootElement);
                });
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { notice ??= Loc.Get("quota.unavailable"); }
        }
        var claude = accounts[0];
        var codex = accounts[1];
        if (Includes(TargetApp.Claude) && !HasSource(At(claude, now)) && ClaudePath is { } path)
        {
            try
            {
                using var snapshot = SafeFiles.OpenLocal(path, ".json");
                var statusline = _claude.Read(LocalStamp.Opened(snapshot), () =>
                {
                    using var doc = WorkMonitorJson.Metadata(snapshot);
                    var cached = ParseAccounts(doc.RootElement)[0];
                    return !HasSource(cached) && cached.UpdatedAt is not null ? cached with { IsApi = true } : cached;
                });
                if (HasSource(statusline)) claude = statusline with { NeedsSignIn = claude.NeedsSignIn };
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        }
        if (Includes(TargetApp.Codex) && !HasSource(At(codex, now))) codex = Codex?.Read(token) ?? codex;
        var visible = new[] { claude, codex }.Where(a => Includes(a.App)).ToArray();
        lock (_refreshSync)
        {
            _nextReset = visible.SelectMany(a => new[] { a.FiveHourResets, a.WeeklyResets })
                .Where(reset => reset is not null && (_lastRefresh is null || reset > _lastRefresh)).Min();
        }
        return new(visible.Select(a => At(a, now)).ToImmutableArray(), notice);
    }
    private static bool HasSource(QuotaAccount account) => account.IsApi || account.FiveHourRemaining is not null || account.WeeklyRemaining is not null;
    private static QuotaAccount At(QuotaAccount account, DateTimeOffset now)
    {
        var stale = account.UpdatedAt is null || now - account.UpdatedAt > TimeSpan.FromMinutes(30);
        double? CurrentValue(double? value, DateTimeOffset? reset) =>
            reset > now || reset is null && !stale && value == 100 ? value : null;
        return account with
        {
            AgeMinutes = account.UpdatedAt is { } time ? (int?)Math.Clamp((now - time).TotalMinutes, 0, int.MaxValue) : null,
            Stale = stale,
            FiveHourRemaining = CurrentValue(account.FiveHourRemaining, account.FiveHourResets),
            WeeklyRemaining = CurrentValue(account.WeeklyRemaining, account.WeeklyResets),
            FiveHourResets = account.FiveHourResets > now ? account.FiveHourResets : null,
            WeeklyResets = account.WeeklyResets > now ? account.WeeklyResets : null
        };
    }
    private static JsonDocument OpenSnapshot(string path)
    {
        using var file = SafeFiles.OpenLocal(path, ".json");
        return WorkMonitorJson.Metadata(file);
    }
    private QuotaSnapshot Publish(QuotaSnapshot next)
    {
        var old = Current;
        if (old.Notice != next.Notice || !old.Accounts.SequenceEqual(next.Accounts))
        { Volatile.Write(ref _snapshot, next); Changed?.Invoke(next); }
        return Current;
    }
    public static QuotaSnapshot Read(string path, DateTimeOffset now, string? notice = null)
    {
        try { using var doc = OpenSnapshot(path); return Parse(doc.RootElement, now, notice); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return new([Unknown(TargetApp.Claude), Unknown(TargetApp.Codex)], Loc.Get("quota.unavailable")); }
    }
    public static QuotaSnapshot Parse(JsonElement root, DateTimeOffset now, string? notice = null) =>
        new(ParseAccounts(root).Select(a => At(a, now)).ToImmutableArray(), notice);

    private static QuotaAccount[] ParseAccounts(JsonElement root)
    {
        var accounts = new List<QuotaAccount>();
        var objects = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var property in root.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Object && (property.NameEquals("claude") || property.NameEquals("codex")))
                    objects[property.Name] = property.Value;
        foreach (var (key, app) in new[] { ("claude", TargetApp.Claude), ("codex", TargetApp.Codex) })
        {
            if (!objects.TryGetValue(key, out var account)) { accounts.Add(Unknown(app)); continue; }
            var updated = Timestamp(account, "updated_at");
            var needsSignIn = app == TargetApp.Claude && WorkMonitorJson.S(account, "refreshStatus") is "no-native-oauth" or "unavailable";
            if (IsApiAccount(account)) { accounts.Add(Unknown(app) with { IsApi = true, NeedsSignIn = needsSignIn }); continue; }
            var reset = account.TryGetProperty("resets", out var r) ? r : default;
            var fiveReset = Timestamp(reset, "five_hour"); var weekReset = Timestamp(reset, "seven_day");
            accounts.Add(new(app, Remaining(account, "five_hour", reset, "five_hour", fiveReset),
                Remaining(account, "seven_day", reset, "seven_day", weekReset), fiveReset, weekReset, updated, true, null)
                { NeedsSignIn = needsSignIn });
        }
        return accounts.ToArray();
    }
    internal static bool IsApiAccount(JsonElement root) => new[] { "plan_type", "auth_mode", "account_type" }
        .Any(key => WorkMonitorJson.S(root, key).ToLowerInvariant() is "api" or "api_key" or "apikey" or "payg");
    internal static QuotaAccount Unknown(TargetApp app) => new(app, null, null, null, null, null, true, null);
    internal static DateTimeOffset? Timestamp(JsonElement root, string key)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds) || !double.IsFinite(seconds)) return null;
        try { return DateTimeOffset.FromUnixTimeMilliseconds(checked((long)(seconds * 1000))); }
        catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException) { return null; }
    }
    internal static (double? Used, DateTimeOffset? Reset) ReadWindow(JsonElement entry, string key)
    {
        var reset = Timestamp(entry, "resets_at");
        var remaining = Remaining(entry, key, entry, "resets_at", reset);
        return remaining is { } value ? (100 - value, reset) : (null, null);
    }
    private static double? Remaining(JsonElement root, string key, JsonElement resetRoot, string resetKey, DateTimeOffset? reset)
    {
        var value = WorkMonitorJson.P(root, key);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var used) || !double.IsFinite(used) || used is < 0 or > 100)
            return null;
        var resetKind = WorkMonitorJson.P(resetRoot, resetKey).ValueKind;
        return reset is not null || used == 0 && resetKind is JsonValueKind.Undefined or JsonValueKind.Null ? 100 - used : null;
    }
}
