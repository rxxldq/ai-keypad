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
    [Fact]
    public void NodeRefreshIsHiddenAndRenewIsExplicitlyFalse()
    {
        using var files = new ServiceFiles();
        var scriptPath = files.FilePath("refresh.js");
        var info = NodeQuotaRefreshRunner.CreateStartInfo(scriptPath); Assert.False(info.UseShellExecute); Assert.True(info.CreateNoWindow);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, info.WindowStyle); Assert.Equal("-e", info.ArgumentList[0]);
        Assert.Contains(".snapshot({renew:false})", info.ArgumentList[1]); Assert.DoesNotContain("renew:true", info.ArgumentList[1]);
        Assert.Equal(new[] { "-e", NodeQuotaRefreshRunner.Script, "--", scriptPath }, info.ArgumentList); Assert.DoesNotContain("token", NodeQuotaRefreshRunner.Script, StringComparison.OrdinalIgnoreCase);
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
    { internal int Calls; public Task<bool> RunAsync(CancellationToken token) { Interlocked.Increment(ref Calls); return Task.FromResult(true); } }
    private sealed class FakeStartup : IStartupEnvironment
    { internal bool Ready, Fullscreen; public bool ExplorerReady => Ready; public bool ForegroundIsFullscreen => Fullscreen; }
}
