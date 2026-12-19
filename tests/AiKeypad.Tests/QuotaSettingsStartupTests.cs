using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

public class QuotaSettingsStartupTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T03:00:00Z");
    [Theory]
    [InlineData(0, 100)] [InlineData(22, 78)] [InlineData(100, 0)]
    public void QuotasConvertUsedToRemainingWithFractionalSecondResets(double used, double remaining)
    {
        using var files = new ServiceFiles();
        var path = files.Json("quota.json", new { claude = new { five_hour = used, seven_day = 18, updated_at = Now.ToUnixTimeSeconds() - 60.5, resets = new { five_hour = Now.ToUnixTimeSeconds() + 100.5, seven_day = Now.ToUnixTimeSeconds() + 300 } } });
        var quota = QuotaService.Read(path, Now); var account = quota.Accounts[0];
        Assert.Equal(remaining, account.FiveHourRemaining); Assert.Equal(82, account.WeeklyRemaining); Assert.False(account.Stale); Assert.Equal(1, account.AgeMinutes);
        Assert.Null(quota.Accounts[1].FiveHourRemaining);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"claude\":{\"five_hour\":0,\"seven_day\":0,\"resets\":{\"five_hour\":1}}}")]
    [InlineData("{\"claude\":{\"five_hour\":\"unknown\",\"resets\":{\"five_hour\":9999999999}}}")]
    [InlineData("{\"claude\":{\"five_hour\":-1,\"resets\":{\"five_hour\":9999999999}}}")]
    [InlineData("{\"claude\":{\"five_hour\":0,\"resets\":{\"five_hour\":\"unknown\"}}}")]
    public void UnknownInvalidAndExpiredQuotaNeverBecomesOneHundred(string json)
    {
        using var doc = JsonDocument.Parse(json); var snapshot = QuotaService.Parse(doc.RootElement, Now);
        Assert.Null(snapshot.Accounts[0].FiveHourRemaining); Assert.True(snapshot.Accounts[0].Stale);
    }
    [Fact]
    public void StaleDataKeepsValueButExposesAgeAndResetForUi()
    {
        using var files = new ServiceFiles(); var path = files.Json("quota.json", new { codex = new { five_hour = 50, updated_at = Now.AddMinutes(-31).ToUnixTimeSeconds(), resets = new { five_hour = Now.AddHours(1).ToUnixTimeSeconds() } } });
        var account = QuotaService.Read(path, Now).Accounts[1]; Assert.True(account.Stale); Assert.Equal(31, account.AgeMinutes); Assert.Equal(50, account.FiveHourRemaining); Assert.NotNull(account.FiveHourResets);
        Assert.NotNull(QuotaService.Read(files.FilePath("missing"), Now).Notice);
        File.WriteAllText(path, "{"); Assert.NotNull(QuotaService.Read(path, Now).Notice);
    }
    [Fact]
    public async Task RefreshIsSingleFlightThrottledAndDoesNotPublishUnchangedSnapshots()
    {
        using var files = new ServiceFiles(); var path = files.Json("quota.json", new { }); var runner = new FakeRunner(); var now = Now;
        var service = new QuotaService(path, runner, () => now); var events = 0; service.Changed += _ => events++;
        await Task.WhenAll(service.RefreshAsync(), service.ReadAsync(), service.RefreshAsync(), service.RefreshAsync()); Assert.Equal(1, runner.Calls); Assert.Equal(1, events);
        now = now.AddSeconds(59); await service.RefreshAsync(); Assert.Equal(1, runner.Calls);
        now = now.AddSeconds(1); await service.RefreshAsync(); Assert.Equal(2, runner.Calls); Assert.Equal(1, events);
    }
    [Theory]
    [InlineData(false, "240")]
    [InlineData(true, "30")]
    public async Task NodeRefreshOnlyRunsAuthStatusWithoutCredentialEnvironment(bool manual, string minAge)
    {
        using var files = new ServiceFiles();
        var scriptPath = files.FilePath("refresh.js");
        var info = NodeQuotaRefreshRunner.CreateStartInfo(scriptPath, manual); Assert.False(info.UseShellExecute); Assert.True(info.CreateNoWindow);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, info.WindowStyle); Assert.Equal("-e", info.ArgumentList[0]);
        info.Environment["EXPECTED_MIN_AGE"] = minAge;
        File.WriteAllText(scriptPath, """
            const assert = require('node:assert/strict');
            const os = require('node:os');
            const cp = require('node:child_process');
            exports.snapshot = async options => {
              assert.equal(options.minAgeSeconds, Number(process.env.EXPECTED_MIN_AGE));
              const removed = ['CLAUDECODE', 'ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'CLAUDE_CODE_OAUTH_TOKEN'];
              for (const key of removed) process.env[key] = 'fake';
              const calls = [];
              cp.spawnSync = (exe, args, start) => {
                calls.push({exe, args, start});
                throw Error('simulated failure');
              };
              assert.equal(typeof options.renew, 'function');
              assert.deepEqual(options.renew('fake-claude', 'unused', 0, {}), {renewal:'auth-status'});
              assert.equal(calls.length, 1);
              const {exe, args, start} = calls[0];
              assert.equal(exe, 'fake-claude');
              assert.deepEqual(args, ['auth', 'status', '--json']);
              assert.ok(!args.includes('-p'));
              assert.equal(start.windowsHide, true);
              assert.equal(start.stdio, 'ignore');
              assert.equal(start.timeout, 10000);
              assert.equal(start.cwd, os.tmpdir());
              for (const key of removed) assert.ok(!(key in start.env));
            };
            """);
        Assert.True(await new NodeQuotaRefreshRunner(_ => info).RunAsync(manual, CancellationToken.None));
    }

    [Fact]
    public async Task ManualRefreshCanRetryAtThirtySecondsWithoutOpeningTheAutomaticGate()
    {
        var now = Now;
        var runner = new FakeRunner();
        var quota = new QuotaService("", runner, () => now);
        await using var schedule = new QuotaRefreshService(quota);
        await schedule.StartAsync();
        now = Now.AddSeconds(29);
        await schedule.RefreshNowAsync();
        Assert.Equal(1, runner.Calls);
        now = Now.AddSeconds(30);
        await schedule.RefreshNowAsync();
        Assert.Equal(2, runner.Calls);
        now = Now.AddSeconds(89);
        await quota.RefreshAsync();
        Assert.Equal(2, runner.Calls);
        now = Now.AddSeconds(90);
        await quota.RefreshAsync();
        Assert.Equal(3, runner.Calls);
    }

    [Fact]
    public async Task ManualRefreshWithNoScriptRereadsLocalDataEvenWithinThirtySeconds()
    {
        using var files = new ServiceFiles();
        var path = files.Json("quota.json", new { claude = new { five_hour = 0, updated_at = Now.ToUnixTimeSeconds() } });
        var now = Now;
        var quota = new QuotaService(path, null, () => now) { IncludesApp = app => app == TargetApp.Claude };
        await using var schedule = new QuotaRefreshService(quota);
        Assert.False((await schedule.RefreshNowAsync()).JustUpdated);
        Assert.True((await schedule.RefreshNowAsync()).JustUpdated);
        now = Now.AddSeconds(1);
        var lastWrite = File.GetLastWriteTimeUtc(path);
        files.Json("quota.json", new { claude = new { five_hour = 30, updated_at = now.ToUnixTimeSeconds(),
            resets = new { five_hour = now.AddHours(1).ToUnixTimeSeconds() } } });
        File.SetLastWriteTimeUtc(path, lastWrite.AddSeconds(2));
        var result = await schedule.RefreshNowAsync();
        Assert.False(result.JustUpdated);
        Assert.Equal(70, Assert.Single(result.Snapshot.Accounts).FiveHourRemaining);
    }

    [Fact]
    public async Task ManualRefreshDuringAutomaticWorkUsesTheSameResultAfterThirtySeconds()
    {
        var runner = new FakeRunner { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var now = Now;
        var quota = new QuotaService("", runner, () => now);
        await using var schedule = new QuotaRefreshService(quota);
        var automatic = quota.RefreshAsync();
        await runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        now = Now.AddSeconds(61);
        var manual = schedule.RefreshNowAsync();
        Assert.False(manual.IsCompleted);
        runner.Hold.SetResult();
        Assert.Same(await automatic, (await manual).Snapshot);
        Assert.Equal(1, runner.Calls);
    }

    [Theory]
    [InlineData(0, 0, 100d)]
    [InlineData(0, 30, 100d)]
    [InlineData(0, 31, null)]
    [InlineData(1, 0, null)]
    public void ResetlessWindowsUseTheSameFreshZeroRule(double used, int age, double? expected)
    {
        var row = new { five_hour = used, seven_day = used, updated_at = Now.AddMinutes(-age).ToUnixTimeSeconds() };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { claude = row, codex = row }));
        Assert.All(QuotaService.Parse(doc.RootElement, Now).Accounts, account =>
        {
            Assert.Equal(expected, account.FiveHourRemaining);
            Assert.Equal(expected, account.WeeklyRemaining);
            Assert.Null(account.FiveHourResets);
            Assert.Null(account.WeeklyResets);
        });
    }

    [Fact]
    public void NativeSourcesAcceptOnlyZeroWithNoReset()
    {
        using var zero = JsonDocument.Parse("""{"used_percentage":0,"used_percent":0,"resets_at":null}""");
        using var nonzero = JsonDocument.Parse("""{"used_percentage":1,"resets_at":null}""");
        using var malformed = JsonDocument.Parse("""{"used_percent":0,"resets_at":"unknown"}""");
        Assert.Equal((0d, (DateTimeOffset?)null), QuotaService.ReadWindow(zero.RootElement, "used_percentage"));
        Assert.Equal((0d, (DateTimeOffset?)null), QuotaService.ReadWindow(zero.RootElement, "used_percent"));
        Assert.Equal(default, QuotaService.ReadWindow(nonzero.RootElement, "used_percentage"));
        Assert.Equal(default, QuotaService.ReadWindow(malformed.RootElement, "used_percent"));
    }

    [Fact]
    public async Task ExpiredWindowRefreshesOnMinuteReadAfterAutomaticGateOpens()
    {
        using var files = new ServiceFiles();
        var path = files.Json("quota.json", new { claude = new
        {
            five_hour = 1, updated_at = Now.ToUnixTimeSeconds(),
            resets = new { five_hour = Now.AddSeconds(40).ToUnixTimeSeconds() }
        } });
        var now = Now;
        var runner = new FakeRunner();
        var quota = new QuotaService(path, runner, () => now);
        await quota.RefreshAsync();
        now = Now.AddSeconds(40);
        await quota.PollAsync(TimeSpan.FromMinutes(5), default, default);
        Assert.Equal(1, runner.Calls);
        now = Now.AddMinutes(1);
        await quota.PollAsync(TimeSpan.FromMinutes(5), default, default);
        Assert.Equal(2, runner.Calls);
        await quota.PollAsync(TimeSpan.FromMinutes(5), default, default);
        Assert.Equal(2, runner.Calls);
        now = Now.AddMinutes(5);
        await quota.PollAsync(TimeSpan.FromMinutes(5), default, default);
        Assert.Equal(2, runner.Calls);
        now = Now.AddMinutes(6);
        await quota.PollAsync(TimeSpan.FromMinutes(5), default, default);
        Assert.Equal(3, runner.Calls);
    }
    [Fact]
    public async Task QuotaStartsOnceAndScheduledRefreshStopsWhenHidden()
    {
        using var files = new ServiceFiles(); var path = files.Json("quota.json", new { }); var runner = new FakeRunner();
        var ticks = Now.UtcTicks; var quota = new QuotaService(path, runner, () => new DateTimeOffset(Interlocked.Read(ref ticks), TimeSpan.Zero));
        await using var schedule = new QuotaRefreshService(quota, TimeSpan.FromMilliseconds(30));
        await schedule.StartAsync(); await schedule.StartAsync(); Assert.Equal(1, runner.Calls);
        Interlocked.Add(ref ticks, TimeSpan.FromMinutes(1).Ticks); await Task.Delay(70); Assert.Equal(1, runner.Calls);
        schedule.SetVisible(true); await Task.Delay(90); Assert.Equal(2, runner.Calls);
        schedule.SetVisible(false); await Task.Delay(50); var count = runner.Calls;
        Interlocked.Add(ref ticks, TimeSpan.FromMinutes(1).Ticks); await Task.Delay(100); Assert.Equal(count, runner.Calls);
    }
    [Fact]
    public void SettingsPersistCollapsedRootQuotaPathAndStartupPreferenceWithoutLosingOtherFields()
    {
        using var files = new ServiceFiles(); var path = files.Json("settings.json", new { futureUi = "retained" }); var store = new SettingsStore(path);
        var value = new PanelSettings(true, files.FilePath("quota.json"), files.Root, false); store.Save(value); Assert.Equal(value, store.Load());
        Assert.Contains("retained", File.ReadAllText(path)); File.WriteAllText(path, "{broken"); Assert.Equal(value, store.Load());
        File.WriteAllText(path, "null"); Assert.Equal(value, store.Load()); store.Save(value); Assert.Equal("null", File.ReadAllText(path));
    }
    [Theory]
    [InlineData("", false, true)] [InlineData("--background", false, false)] [InlineData("--startup", true, true)]
    [InlineData("--STARTUP --background", true, true)] [InlineData("--probe --startup", true, false)]
    public void StartupArgumentsAreExactAndLegacyBackgroundStillWorks(string args, bool startup, bool panel)
    {
        var options = StartupOptions.Parse(args.Split(' ', StringSplitOptions.RemoveEmptyEntries)); Assert.Equal(startup, options.Startup); Assert.Equal(panel, options.ShowPanel);
        Assert.False(StartupOptions.Parse(["x--startup", "--startup=yes"]).Startup);
        Assert.Equal("\"C:\\Example\\Program Files\\AiKeypad.exe\" --startup", StartupOptions.RunCommand(@"C:\Example\Program Files\AiKeypad.exe"));
    }
    [Fact]
    public void StartupRegistrationDistinguishesCurrentPathFromAnOldInstallation()
    {
        using var files = new ServiceFiles();
        var old = files.FilePath("old keypad/AiKeypad.exe");
        var current = files.FilePath("current keypad/AiKeypad.exe");
        Assert.Equal(StartupRegistrationState.Elsewhere, MicroStartupRegistration.CommandState(StartupOptions.RunCommand(old), current));
        Assert.Equal(StartupRegistrationState.Current, MicroStartupRegistration.CommandState(StartupOptions.RunCommand(current.ToUpperInvariant()), current));
        Assert.Equal(StartupRegistrationState.Off, MicroStartupRegistration.CommandState(null, current));
    }
    [Fact]
    public async Task StartupWaitsForExplorerAsksOnceHonorsSettingAndSuppressesFullscreen()
    {
        var environment = new FakeStartup { Ready = true }; var coordinator = new StartupCoordinator(environment);
        Assert.True(await coordinator.ShouldShowLauncherAsync(new(false, true, false), new())); Assert.False(await coordinator.ShouldShowLauncherAsync(new(false, true, false), new()));
        environment.Fullscreen = true; Assert.False(await new StartupCoordinator(environment).ShouldShowLauncherAsync(new(false, true, false), new()));
        environment.Fullscreen = false; Assert.False(await new StartupCoordinator(environment).ShouldShowLauncherAsync(new(false, true, false), new(AskOnStartup: false)));
        environment.Ready = false; Assert.False(await new StartupCoordinator(environment, TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(5)).ShouldShowLauncherAsync(new(false, true, false), new()));
        Assert.False(await new StartupCoordinator(environment).ShouldShowLauncherAsync(new(false, false, true), new()));
    }
    private sealed class FakeRunner : IQuotaRefreshRunner
    {
        internal int Calls;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource? Hold { get; init; }
        public async Task<bool> RunAsync(bool manual, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            if (Hold is not null) await Hold.Task.WaitAsync(token);
            return true;
        }
    }
    private sealed class FakeStartup : IStartupEnvironment
    { internal bool Ready, Fullscreen; public bool ExplorerReady => Ready; public bool ForegroundIsFullscreen => Fullscreen; }
}
