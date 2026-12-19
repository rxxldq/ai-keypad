using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

public sealed class GeneralFix1SourceTests
{
    [Fact]
    public void RelativeCodexDatabaseAndClaudeDirectoryAreNotRead()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var rollout = files.FilePath("rollout.jsonl");
        File.WriteAllText(rollout, JsonSerializer.Serialize(new
        {
            type = "event_msg", timestamp = now, payload = new
            {
                type = "token_count", rate_limits = new
                {
                    limit_id = "codex", primary = new { used_percent = 13, window_minutes = 300, resets_at = now.AddHours(1).ToUnixTimeSeconds() }
                }
            }
        }) + "\n");
        var db = files.Database("state.sqlite", $"CREATE TABLE threads(id,rollout_path,recency_at_ms); INSERT INTO threads VALUES ('one','{rollout}',1);");
        var directory = Directory.CreateDirectory(files.FilePath("claude")).FullName;
        File.WriteAllText(Path.Combine(directory, "local_fixture.json"), """{"sessionId":"one","title":"fixture"}""");
        var home = Directory.GetCurrentDirectory();
        Assert.Null(new CodexQuotaSource(Path.GetRelativePath(home, db), files.Root).Read(default));
        Assert.Empty(new ClaudeConversationSource(Path.GetRelativePath(home, directory), files.FilePath("unused")).Read().Items);
    }

    [Fact]
    public void RelativeRouteRecordIsNotRead()
    {
        using var files = new ServiceFiles();
        var route = files.FilePath("routes.jsonl");
        File.WriteAllText(route, """{"taskId":"fixture","phaseId":"one","decision":{"dispatchAllowed":true}}""" + "\n");
        var missing = files.FilePath("missing");
        var paths = new WorkMonitorPaths(missing, missing, missing, missing, missing, Path.GetRelativePath(Directory.GetCurrentDirectory(), route));
        var collector = new WorkMonitorCollector(paths, includesApp: app => app == TargetApp.Codex);
        Assert.Empty(collector.Read().Routes);
    }

    [Fact]
    public async Task NamedStreamsCannotBeUsedAsSnapshots()
    {
        using var files = new ServiceFiles();
        var file = files.Json("snapshot.json", new { });
        var now = DateTimeOffset.UtcNow;
        var stream = file + ":fixture.json";
        File.WriteAllText(stream, JsonSerializer.Serialize(new
        {
            claude = new { five_hour = 10, updated_at = now.ToUnixTimeSeconds(), resets = new { five_hour = now.AddHours(1).ToUnixTimeSeconds() } }
        }));
        Assert.Null((await new QuotaService(stream, null, () => now).ReadAsync()).Accounts[0].FiveHourRemaining);
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(false, false, 0)]
    public async Task ConfiguredRefreshRunsWithEitherQuotaProviderVisible(bool claude, bool codex, int calls)
    {
        var runner = new CountRefresh();
        var service = new QuotaService("", runner) { IncludesApp = app => app == TargetApp.Claude ? claude : codex };
        await service.RefreshAsync();
        Assert.Equal(calls, runner.Calls);
    }

    [Fact]
    public async Task ExpiredSnapshotWindowGivesWayToLocalUsage()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var snapshot = files.Json("snapshot.json", new { claude = Account(95, now.AddSeconds(-1)) });
        var local = files.Json("local.json", new { claude = Account(23, now.AddHours(2)) });
        var service = new QuotaService(snapshot, null, () => now) { ClaudePath = local };
        Assert.Equal(77, (await service.ReadAsync()).Accounts[0].FiveHourRemaining);
        object Account(int used, DateTimeOffset reset) => new { five_hour = used, updated_at = now.ToUnixTimeSeconds(),
            resets = new { five_hour = reset.ToUnixTimeSeconds() } };
    }

    private sealed class CountRefresh : IQuotaRefreshRunner
    {
        internal int Calls { get; private set; }
        public Task<bool> RunAsync(bool manual, CancellationToken cancellationToken) { Calls++; return Task.FromResult(true); }
    }
}
