using System.IO;
using System.Text.Json.Nodes;

namespace AiKeypad.Tests;

public sealed class GeneralFix1SettingsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsSavePreservesUnreadableFileAndRetriesChanges(bool locked)
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        const string original = """{"theme":"blue","future":42}""";
        File.WriteAllText(path, locked ? original : "{broken");
        var store = new SettingsStore(path);
        using (var exclusive = locked ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            var settings = store.Load();
            Assert.Equal(new PanelSettings(), settings);
            Assert.False(store.TrySave(settings with { DivisionSeen = true }));
        }
        Assert.Equal(locked ? original : "{broken", File.ReadAllText(path));
        File.WriteAllText(path, original);
        store.Save(new PanelSettings { DivisionSeen = true });
        Assert.True(store.Load().DivisionSeen);
        Assert.Equal("blue", store.Load().Theme);
        Assert.Contains("42", File.ReadAllText(path));
    }

    [Fact]
    public void SettingsSaveMergesOnlyChangesAgainstLoadedSettings()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        File.WriteAllText(path, """{"theme":"blue","appVisibility":{"claude":true,"codex":true}}""");
        var store = new SettingsStore(path);
        var settings = store.Load();
        File.WriteAllText(path, """{"theme":"graphite","quotaSnapshotPath":"new-value","features":{"division":false},"appVisibility":{"claude":true,"codex":false,"future":true}}""");
        store.Save(settings with { DivisionSeen = true, AppVisibility = settings.AppVisibility.SetItem("claude", false) });

        var saved = store.Load();
        Assert.Equal("graphite", saved.Theme);
        Assert.Equal("new-value", saved.QuotaSnapshotPath);
        Assert.False(saved.Division);
        Assert.True(saved.DivisionSeen);
        Assert.False(saved.AppVisibility["claude"]);
        Assert.False(saved.AppVisibility["codex"]);
        Assert.True(saved.AppVisibility["future"]);
    }

    [Fact]
    public void ProjectsSaveLeavesAnUnrelatedTemporaryFileIntact()
    {
        using var files = new ServiceFiles();
        var path = files.Json("projects.json", new { projects = new[] { new { app = "Claude", name = "Fixture" } } });
        File.WriteAllText(path + ".tmp", "other writer");
        var store = new ProjectsStore(path);
        store.RecordChoice("fixture", Assert.Single(store.Read().Projects));
        Assert.Equal("other writer", File.ReadAllText(path + ".tmp"));
        Assert.Single(store.Read().Preferences);
    }

    [Fact]
    public void ProjectsSaveRetriesPendingChangesAfterReadFailure()
    {
        using var files = new ServiceFiles();
        var path = files.Json("projects.json", new { projects = new[] { new { app = "Claude", name = "Fixture" } } });
        var store = new ProjectsStore(path);
        var project = Assert.Single(store.Read().Projects);
        File.WriteAllText(path, "{broken");
        Assert.False(store.TryRecordChoice("first", project));
        Assert.Equal("{broken", File.ReadAllText(path));
        File.WriteAllText(path, """{"future":42,"preferences":[]}""");
        Assert.True(store.TryRecordChoice("second", project));
        Assert.Equal(new[] { "first", "second" }, store.Read().Preferences.Select(p => p.Keyword).Order());
        Assert.Contains("42", File.ReadAllText(path));
    }

    [Fact]
    public void PositionSavePreservesUnreadableFileAndUnchangedCoordinate()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("position.json");
        File.WriteAllText(path, "{broken");
        var previous = new PixelRect(30, 40, 340, 200);
        var changed = previous with { Left = 50 };
        Assert.False(PositionStore.Save(changed, previous, path));
        Assert.Equal("{broken", File.ReadAllText(path));
        File.WriteAllText(path, """{"X":30,"Y":200,"future":42}""");
        Assert.True(PositionStore.Save(changed, previous, path));
        var saved = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(50, saved["X"]!.GetValue<int>());
        Assert.Equal(200, saved["Y"]!.GetValue<int>());
        Assert.Equal(42, saved["future"]!.GetValue<int>());
    }

}
