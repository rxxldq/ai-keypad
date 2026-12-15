using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public class Stage6bTests
{
    private static string HostPath(string name) => Path.Combine(Path.GetFullPath("Example"), name);

    [Fact]
    public void InventoryDetectsZeroOneThreeAndInstallUninstallWithoutClearingOnError()
    {
        var packages = new HashSet<string>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fail = false;
        var inventory = new AppAvailability();
        var detector = new AppDetector(family => fail ? throw new IOException() : packages.Contains(family),
            path => paths.Contains(path), _ => false, _ => [], variable => HostPath(variable));
        bool Refresh(string? foreground = null) => inventory.ApplyDetected(detector.Scan(AppCatalog.BuiltIns, foreground), new());
        Assert.False(Refresh());
        Assert.Empty(inventory.Visible);
        Assert.False(Refresh(HostPath("claude.exe")));
        packages.Add("Claude_pzs8sxrjxfjjc");
        Assert.True(Refresh());
        Assert.Equal(new[] { TargetApp.Claude }, inventory.Visible.Select(a => a.Id));
        packages.Add("OpenAI.Codex_2p2nqsd0c76g0");
        paths.Add(Path.Combine(HostPath("LOCALAPPDATA"), @"Programs\Nimbalyst\Nimbalyst.exe"));
        Assert.True(Refresh());
        Assert.Equal(new[] { TargetApp.Claude, TargetApp.Codex, TargetApp.Nimbalyst }, inventory.Visible.Select(a => a.Id));
        Assert.False(Refresh());
        fail = true;
        Assert.False(Refresh());
        Assert.Equal(3, inventory.Visible.Count);
        fail = false;
        packages.Clear(); paths.Clear();
        Assert.True(Refresh());
        Assert.Empty(inventory.Visible);
    }

    [Fact]
    public void PathOnlyAppsUseFixedLocationsAndClaudeWebAppIsIgnored()
    {
        var detector = new AppDetector(_ => false, _ => false, _ => false, _ => [], variable => HostPath(variable));
        var web = Path.Combine(HostPath("LOCALAPPDATA"), @"Google\Chrome\Application\chrome_proxy.exe");
        Assert.Empty(detector.Scan(AppCatalog.BuiltIns, web)!);
        Assert.False(AppDetector.MatchesUninstall("Claude", @"Google\Chrome", "Nimbalyst "));
        Assert.False(AppDetector.MatchesUninstall("Nimbalyst 1", @"Google\Chrome", "Nimbalyst "));
        var copilot = Path.Combine(HostPath("ProgramFiles(x86)"), @"Microsoft\Copilot\Application\1.2.3.4\copilotapp.exe");
        var matched = Assert.Single(detector.Scan(AppCatalog.BuiltIns, copilot)!);
        Assert.Equal("copilot", matched.Id.Id);
        Assert.Equal(AppCapability.None, matched.Capabilities);
        Assert.False(matched.Supports(KeyAction.Approve));
    }

    [Theory]
    [InlineData("""{"id":"claude","displayName":"Local","buttons":{"approve":["Fake"]}}""")]
    [InlineData("""{"id":"new-app","path":"C:\\Example\\App.exe","approve":["Fake"]}""")]
    [InlineData("""{"id":"codex","path":"C:\\Example\\ChatGPT.exe"}""")]
    [InlineData("""{"id":"codex","hidden":"yes"}""")]
    public void InvalidOverridesAreIgnoredAtomically(string invalid)
    {
        var catalog = AppCatalog.WithOverrides("""{"applications":[{"id":"claude","hidden":true},""" + invalid + "]}",
            out var notice);
        Assert.NotNull(notice);
        Assert.False(catalog.Single(a => a.Id == TargetApp.Claude).Hidden);
        Assert.Equal(AppCatalog.BuiltIns.Count, catalog.Count);
    }

    [Fact]
    public void OverrideCanAddHideAndRenameWithNoActionPrivileges()
    {
        var path = HostPath("fixture-editor.exe");
        var catalog = AppCatalog.WithOverrides(JsonSerializer.Serialize(new { applications = new object[]
        {
            new { id = "codex", displayName = "Local Codex", hidden = true },
            new { id = "fixture", displayName = "Fixture", path }
        }}), out var notice);
        Assert.Null(notice);
        var codex = catalog.Single(a => a.Id == TargetApp.Codex);
        Assert.Equal("Local Codex", codex.DisplayName);
        Assert.True(codex.Hidden);
        var added = catalog.Single(a => a.Id.Id == "fixture");
        Assert.Equal(path, added.ExactPath);
        Assert.All(Enum.GetValues<KeyAction>(), action => Assert.False(added.Supports(action)));
        var inventory = new AppAvailability();
        Assert.True(inventory.ApplyDetected([codex, added], new()));
        Assert.Equal(added, Assert.Single(inventory.Visible));
    }

    [Theory]
    [InlineData(null)] [InlineData("relative.exe")] [InlineData("cmd.exe")] [InlineData("pwsh.exe")]
    [InlineData("chrome.exe")] [InlineData("msedge_proxy.exe")] [InlineData("1Password.exe")]
    [InlineData("mstsc.exe")] [InlineData("AiKeypad.exe")]
    public void ManualApplicationsRejectUnknownPathAndProhibitedImages(string? name)
    {
        var path = name is "relative.exe" or null ? name : HostPath(name);
        Assert.NotNull(AppCatalog.ManualRefusal(path));
    }

    [Fact]
    public void ManualApplicationRejectsWindowsSystemDirectoryAndAllowsNormalImage()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows, Environment.SpecialFolderOption.DoNotVerify);
        Assert.NotNull(AppCatalog.ManualRefusal(Path.Combine(system, "System32", "different.exe")));
        Assert.Null(AppCatalog.ManualRefusal(HostPath("fixture-editor.exe")));
    }

    [Fact]
    public void ManualSettingsCannotReplaceBuiltInRecognitionOnlyIdentity()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolderOption.DoNotVerify),
            @"Microsoft VS Code\Code.exe");
        var catalog = AppCatalog.WithManual(AppCatalog.BuiltIns, [path]);
        Assert.DoesNotContain(catalog, a => a.Manual && a.ExactPath == path);
        Assert.Equal("vscode", AppDetector.Windows.Identify(catalog, path)?.Id.Id);
    }

    [Fact]
    public void UnchangedAndFailedDetectionDoesNotRenderAndRecognitionOnlyKeysAreDisabled() => PresentationTests.Sta(() =>
    {
        var metrics = new ReadMetrics();
        var inventory = new AppAvailability();
        var view = new PanelView { Metrics = metrics, Apps = inventory.Visible };
        view.Resources.MergedDictionaries.Add(Theme.Resources);
        inventory.Changed += () =>
        {
            view.Apps = inventory.Visible;
            view.Render();
        };
        var app = AppCatalog.BuiltIns.Single(a => a.Id.Id == "cursor");
        var settings = new PanelSettings();
        view.Target = new(123, app.Id);
        inventory.ApplyDetected([app], settings);
        view.Measure(new(342, double.PositiveInfinity));
        view.Arrange(new(0, 0, 342, view.DesiredSize.Height));
        view.UpdateLayout();
        Assert.Equal(1, metrics.Renders);
        var names = PresentationTests.Tree(view).OfType<System.Windows.Controls.TextBlock>().Select(t => t.Text).ToArray();
        Assert.DoesNotContain(names, text => text.Contains("Cursor", StringComparison.Ordinal));
        Assert.DoesNotContain("Claude", names);
        Assert.DoesNotContain("Codex", names);
        Assert.False(Answer3Tests.NewChatButton(view).IsEnabled);
        inventory.ApplyDetected([app], settings);
        inventory.ApplyDetected(null, settings);
        Assert.Equal(1, metrics.Renders);
        inventory.ApplyDetected([], settings);
        Assert.Equal(2, metrics.Renders);
    });

    [Fact]
    public void VisibilityAndManualPathsRoundTripWithoutLosingOtherSettings()
    {
        using var files = new ServiceFiles();
        var store = new SettingsStore(files.Json("settings.json", new { other = 42 }));
        var path = files.FilePath("fixture-editor.exe");
        var settings = store.Load();
        store.Save(settings with { AppVisibility = settings.AppVisibility.Add("claude", false), ManualAppPaths = [path] });
        var saved = store.Load();
        Assert.False(saved.AppVisibility["claude"]);
        Assert.Equal(path, Assert.Single(saved.ManualAppPaths));
        using var doc = JsonDocument.Parse(File.ReadAllText(files.FilePath("settings.json")));
        Assert.Equal(42, doc.RootElement.GetProperty("other").GetInt32());
    }

    [Fact]
    public async Task UnavailableAppsSkipAllProviderReadsAndOnlyAvailableQuotaIsPublished()
    {
        using var files = new ServiceFiles();
        var metrics = new ReadMetrics();
        var path = files.FilePath("unused");
        var projects = new ProjectCatalog(path, path, path, new(files.FilePath("projects.json")), path)
            { IncludesApp = _ => false, Metrics = metrics };
        await using var conversations = new ConversationService([new UnreadableConversationSource()])
            { IncludesApp = _ => false, Metrics = metrics };
        var work = new WorkMonitorCollector(new(path, path, path, path, path, path), metrics: metrics, includesApp: _ => false);
        var quota = new QuotaService(path, null) { Metrics = metrics, IncludesApp = _ => false, ClaudePath = path, Codex = new(path, path) };
        Assert.Empty((await projects.RefreshAsync()).Unavailable);
        Assert.Empty((await conversations.ReadOnceAsync()).Unavailable);
        Assert.Empty(work.Read().Notices);
        Assert.Empty((await quota.ReadAsync()).Accounts);
        Assert.Empty(metrics.Snapshot());
        var quotaForOne = new QuotaService("", null) { IncludesApp = app => app == TargetApp.Codex };
        Assert.Equal(TargetApp.Codex, Assert.Single((await quotaForOne.ReadAsync()).Accounts).App);
    }

    private sealed class UnreadableConversationSource : IConversationSource
    {
        public TargetApp App => TargetApp.Claude;
        public ConversationResult Read() => throw new IOException("Fixture must not be read");
    }

}
