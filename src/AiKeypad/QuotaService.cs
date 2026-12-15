using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace AiKeypad;

public sealed record QuotaAccount(TargetApp App, double? FiveHourRemaining, double? WeeklyRemaining,
    DateTimeOffset? FiveHourResets, DateTimeOffset? WeeklyResets, DateTimeOffset? UpdatedAt, bool Stale, int? AgeMinutes)
{
    internal bool IsApi { get; init; }
}
public sealed record QuotaSnapshot(ImmutableArray<QuotaAccount> Accounts, string? Notice);
public interface IQuotaRefreshRunner { Task<bool> RunAsync(CancellationToken cancellationToken); }
public sealed class NodeQuotaRefreshRunner(Func<ProcessStartInfo> startInfo) : IQuotaRefreshRunner
{
    internal int LastProcessId { get; private set; }
    public const string Script = "require(process.argv[1]).snapshot({renew:false}).then(()=>process.exit(0),()=>process.exit(1))";
    public static ProcessStartInfo CreateStartInfo(string scriptPath)
    {
        var start = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add("-e"); start.ArgumentList.Add(Script); start.ArgumentList.Add("--"); start.ArgumentList.Add(scriptPath);
        return start;
    }
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var process = new Process { StartInfo = startInfo() };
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
            ? new NodeQuotaRefreshRunner(() => NodeQuotaRefreshRunner.CreateStartInfo(SafeFiles.LocalFile(script))) : null)
        {
            Codex = new(Path.Combine(codex, "state_5.sqlite"), Path.Combine(codex, "sessions")),
            ClaudePath = Path.Combine(AppPaths.Root, ClaudeStatusline.QuotaFile),
            IncludesApp = includesApp
        };
    }
    private readonly SemaphoreSlim _gate = new(1);
    private readonly StampedSource<QuotaAccount[]> _input = new();
    internal ReadMetrics? Metrics { get; set; }
    private DateTimeOffset? _lastRefresh;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private QuotaSnapshot _snapshot = new([], null);
    public QuotaSnapshot Current => Volatile.Read(ref _snapshot);
    // Events run on a worker thread; a UI must dispatch them to its own context.
    public event Action<QuotaSnapshot>? Changed;
    public Task<QuotaSnapshot> RefreshAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _clock();
            bool? success = null;
            if (runner is not null && (Includes(TargetApp.Claude) || Includes(TargetApp.Codex)) &&
                (_lastRefresh is null || now - _lastRefresh >= TimeSpan.FromSeconds(60)))
            {
                _lastRefresh = now;
                try { success = await runner.RunAsync(cancellationToken).ConfigureAwait(false); }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { success = false; }
            }
            return Publish(ReadCached(_clock(), cancellationToken, success == false ? Loc.Get("quota.refreshFailed") : null));
        }
        finally { _gate.Release(); }
    }, cancellationToken);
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
                    return Parse(doc.RootElement, DateTimeOffset.MinValue).Accounts.ToArray();
                });
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { notice ??= Loc.Get("quota.unavailable"); }
        }
        var claude = At(accounts[0], now);
        var codex = At(accounts[1], now);
        if (Includes(TargetApp.Claude) && !HasSource(claude) && ClaudePath is { } path)
        {
            try
            {
                using var snapshot = SafeFiles.OpenLocal(path, ".json");
                claude = _claude.Read(LocalStamp.Opened(snapshot), () =>
                {
                    using var doc = WorkMonitorJson.Metadata(snapshot);
                    var cached = Parse(doc.RootElement, DateTimeOffset.MinValue).Accounts[0];
                    return !HasSource(cached) && cached.UpdatedAt is not null ? cached with { IsApi = true } : cached;
                });
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        }
        if (Includes(TargetApp.Codex) && !HasSource(codex)) codex = Codex?.Read(token) ?? codex;
        return new(new[] { claude, codex }.Where(a => Includes(a.App)).Select(a => At(a, now)).ToImmutableArray(), notice);
    }
    private static bool HasSource(QuotaAccount account) => account.IsApi || account.FiveHourRemaining is not null || account.WeeklyRemaining is not null;
    private static QuotaAccount At(QuotaAccount account, DateTimeOffset now) => account with
    {
        AgeMinutes = account.UpdatedAt is { } time ? (int?)Math.Clamp((now - time).TotalMinutes, 0, int.MaxValue) : null,
        Stale = account.UpdatedAt is null || now - account.UpdatedAt > TimeSpan.FromMinutes(30),
        FiveHourRemaining = account.FiveHourResets > now ? account.FiveHourRemaining : null,
        WeeklyRemaining = account.WeeklyResets > now ? account.WeeklyRemaining : null,
        FiveHourResets = account.FiveHourResets > now ? account.FiveHourResets : null,
        WeeklyResets = account.WeeklyResets > now ? account.WeeklyResets : null
    };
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
    public static QuotaSnapshot Parse(JsonElement root, DateTimeOffset now, string? notice = null)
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
            if (IsApiAccount(account)) { accounts.Add(Unknown(app) with { IsApi = true }); continue; }
            var reset = account.TryGetProperty("resets", out var r) ? r : default;
            var fiveReset = Timestamp(reset, "five_hour"); var weekReset = Timestamp(reset, "seven_day");
            accounts.Add(At(new(app, Remaining(account, "five_hour", fiveReset, DateTimeOffset.MinValue),
                Remaining(account, "seven_day", weekReset, DateTimeOffset.MinValue), fiveReset, weekReset, updated, true, null), now));
        }
        return new(accounts.ToImmutableArray(), notice);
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
        var remaining = Remaining(entry, key, reset, DateTimeOffset.MinValue);
        return remaining is { } value ? (100 - value, reset) : (null, null);
    }
    private static double? Remaining(JsonElement root, string key, DateTimeOffset? resets, DateTimeOffset now) =>
        resets > now && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var used) && double.IsFinite(used) && used is >= 0 and <= 100 ? 100 - used : null;
}
