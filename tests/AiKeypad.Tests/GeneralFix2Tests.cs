using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiKeypad.Tests;

public sealed class GeneralFix2Tests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ClaudeRollbackPreservesWritesRacingItsReplacements(int races)
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        File.WriteAllText(path, "{}");
        var count = 0;
        var store = new ClaudeStatuslineSettings(path, state)
        {
            BeforeSettingsReplace = () => File.WriteAllText(path, "{\"revision\":0}"),
            BeforeSettingsRollback = () =>
            {
                if (++count <= races) File.WriteAllText(path, $$"""{"revision":{{count}}}""");
            }
        };

        Assert.Equal(StatuslineChange.Conflict, store.Enable(executable, null));
        if (races == 1)
        {
            Assert.Equal("{\"revision\":1}", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(files.Root, "*.previous"));
        }
        else
        {
            Assert.Equal(3, count);
            Assert.Equal("{\"revision\":2}", File.ReadAllText(path));
            Assert.Contains(Directory.GetFiles(files.Root, "*.previous"), file => File.ReadAllText(file) == "{\"revision\":3}");
        }
    }

    [Fact]
    public void ClaudeInterruptionAfterReplacementLeavesTheDisplacedVersionRecoverable()
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        File.WriteAllText(path, "{}");
        var store = new ClaudeStatuslineSettings(path, state)
        {
            BeforeSettingsReplace = () => File.WriteAllText(path, "{\"external\":true}"),
            AfterSettingsReplace = () => throw new IOException("Interrupted")
        };

        Assert.Equal(StatuslineChange.Unavailable, store.Enable(executable, null));
        Assert.True(new ClaudeStatuslineSettings(path, state).IsInstalled);
        Assert.Contains(Directory.GetFiles(files.Root, "settings.json.*"), file => File.ReadAllText(file) == "{\"external\":true}");
    }

    [Fact]
    public void LocalJsonSuccessCleansOnlyItsOwnOldTemporaryNames()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var previous = temp + ".previous";
        File.WriteAllText(path, "{}");
        foreach (var file in new[] { temp, previous, path + ".editor.tmp", path + ".tmp" }) File.WriteAllText(file, "{}");
        LocalJsonFile.Write(path, File.ReadAllBytes(path), new JsonObject { ["enabled"] = true });
        Assert.False(File.Exists(temp));
        Assert.False(File.Exists(previous));
        Assert.True(File.Exists(path + ".editor.tmp"));
        Assert.True(File.Exists(path + ".tmp"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ClaudeRecoveryReadsDamagedRecordsIndependently(bool activeDamaged, bool invocationDamaged)
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        const string original = """{"statusLine":{"type":"command","command":"echo fixture"}}""";
        File.WriteAllText(path, original);
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var installed = File.ReadAllText(path);
        var (active, invocation, id) = Records(state);
        if (activeDamaged) File.WriteAllText(active, "{broken");
        if (invocationDamaged) File.WriteAllText(invocation, "{broken");
        var menu = store.Menu(executable, desktopVisible: false);
        Assert.True(menu.Visible);
        Assert.True(menu.Installed);
        Assert.Equal(activeDamaged && invocationDamaged, menu.RecoveryMissing);
        if (!(activeDamaged && invocationDamaged))
        {
            Assert.Equal("echo fixture", store.Invocation(id)?.OriginalCommand);
            Assert.Equal(StatuslineChange.Changed, store.Disable());
            Assert.Equal(original, File.ReadAllText(path));
        }
        else
        {
            Assert.Equal(StatuslineChange.RecoveryMissing, store.Disable());
            Assert.Equal(installed, File.ReadAllText(path));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClaudeMovedWrapperIsRecognizedWithoutInvocationAndCustomSuffixIsRejected(bool bash)
    {
        using var files = new ServiceFiles();
        var (path, state, _) = StatuslineFiles(files);
        var before = files.FilePath("old ' folder/AiKeypad.exe");
        var after = files.FilePath("new/AiKeypad.exe");
        File.WriteAllText(path, """{"statusLine":{"type":"command","command":"echo 'fixture'"}}""");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(before, bash ? "fixture-bash" : null));
        var (active, invocation, _) = Records(state);
        File.Delete(invocation);
        var moved = store.Menu(after, desktopVisible: false);
        Assert.True(moved.Installed);
        Assert.True(moved.Repair);
        File.Delete(active);

        var settings = JsonNode.Parse(File.ReadAllText(path))!;
        var status = settings["statusLine"]!;
        status["command"] = status["command"]!.GetValue<string>() + "; echo custom";
        File.WriteAllText(path, settings.ToJsonString());
        Assert.False(store.IsInstalled);
    }

    [Fact]
    public void ManualSettingsSaveWaitsForReadableFileAfterStartupReadFailed()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        File.WriteAllText(path, "{broken");
        var store = new SettingsStore(path);
        var changed = store.Load() with { Theme = "graphite" };
        File.Delete(path);
        Assert.False(store.TrySave(changed));
        Assert.False(store.TrySave(changed with { DivisionSeen = true }));
        Assert.False(File.Exists(path));
        File.WriteAllText(path, """{"future":42}""");
        Assert.True(store.TrySave(changed with { DivisionSeen = true }));
        Assert.Equal("graphite", store.Load().Theme);
        Assert.True(store.Load().DivisionSeen);
        Assert.Contains("42", File.ReadAllText(path));
    }

    [Fact]
    public async Task ClaudeCleanupReadsCurrentSettingsBeforeDeletingBackupsOrOrphans()
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        File.WriteAllText(path, "{}");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var (active, invocation, _) = Records(state);
        for (var i = 0; i < 3; i++) File.WriteAllText(path + ".aikeypad-" + Guid.NewGuid().ToString("N") + ".bak", "{}");
        var orphan = Path.Combine(state, "claude-statusline-" + Guid.NewGuid().ToString("N") + ".json");
        File.Copy(invocation, orphan);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)) await store.CleanupAfterStartupAsync();
        Assert.Equal(4, Directory.GetFiles(files.Root, "*.bak").Length);
        Assert.True(File.Exists(orphan));
        await store.CleanupAfterStartupAsync();
        Assert.Equal(3, Directory.GetFiles(files.Root, "*.bak").Length);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(active));
        Assert.True(File.Exists(invocation));
    }

    [Fact]
    public async Task CatalogKeepsUnverifiedNetworkRootsInAllThreeSources()
    {
        using var files = new ServiceFiles();
        const string network = @"\\example.invalid\share\project";
        var codex = files.Database("codex.sqlite", "CREATE TABLE projects(id,name); CREATE TABLE project_roots(project_id,path);" +
            $"INSERT INTO projects VALUES('codex','Codex fixture'); INSERT INTO project_roots VALUES('codex','{network}');");
        var nim = files.Database("nim.sqlite", "CREATE TABLE ai_sessions(workspace_id,last_activity);");
        var settings = files.Json("nim.json", new { recent = new { workspaces = new[] { new { id = "nim", path = network } } } });
        var store = new ProjectsStore(files.Json("projects.json", new { projects = new[] { new { app = "Claude", id = "manual", name = "Manual fixture", path = network } } }));
        var catalog = new ProjectCatalog(codex, nim, settings, store, files.FilePath("claude-fixture"));
        var snapshot = await catalog.RefreshAsync();
        Assert.Equal(3, snapshot.Projects.Length);
        Assert.All(snapshot.Projects, project =>
        {
            Assert.Equal(network, project.Path);
            Assert.Null(project.DirectoryExists);
            Assert.False(project.HasMissingDirectory);
        });
    }

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Removable)]
    public void CatalogSkipsExistenceProbeForDrivesThatAreNotFixed(DriveType kind)
    {
        Assert.Null(ProjectCatalog.ProbeDirectory(@"C:\Example\fixture", _ => kind,
            _ => throw new InvalidOperationException("Directory probe reached a non-fixed drive")));
        Assert.False(ProjectCatalog.ProbeDirectory(@"C:\Example\fixture", _ => DriveType.Fixed, _ => false));
    }

    [Fact]
    public void ClaudeRecoveryRejectsRecordsForTheRightIdButAnotherCommand()
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        File.WriteAllText(path, """{"statusLine":{"type":"command","command":"echo fixture"}}""");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var (active, invocation, _) = Records(state);
        var activeRecord = JsonNode.Parse(File.ReadAllText(active))!;
        activeRecord["Command"] = activeRecord["Command"]!.GetValue<string>().Replace("AiKeypad.exe", "other/AiKeypad.exe");
        activeRecord["OriginalToken"] = JsonSerializer.Serialize("echo unrelated");
        File.WriteAllText(active, activeRecord.ToJsonString());
        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.Contains("echo fixture", File.ReadAllText(path));
    }

    [Fact]
    public void ClaudeRecoveryStillShowsRestoreWithStructurallyDamagedRecords()
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        File.WriteAllText(path, "{}");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var installed = File.ReadAllBytes(path);
        var (active, invocation, id) = Records(state);
        File.WriteAllText(active, JsonSerializer.Serialize(new { Id = id, Command = "damaged" }));
        File.WriteAllText(invocation, """{"InstalledCommand":"damaged"}""");
        Assert.Equal(new StatuslineMenu(true, true, false, RecoveryMissing: true), store.Menu(executable, desktopVisible: false));
        Assert.Equal(StatuslineChange.RecoveryMissing, store.Disable());
        Assert.Equal(installed, File.ReadAllBytes(path));
    }

    [Fact]
    public void ClaudeExactRecordAllowsAnExecutableRenamedByTheUser()
    {
        using var files = new ServiceFiles();
        var (path, state, _) = StatuslineFiles(files);
        var renamed = files.FilePath("Renamed keypad.exe");
        File.WriteAllText(path, "{}");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(renamed, null));
        Assert.True(store.Menu(renamed, desktopVisible: false).Installed);
        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.Equal("{}", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("", "", "", "", false)]
    [InlineData("", ",", "", "", true)]
    [InlineData("", "/* post, */ , // keep,\r\n", "\"next\":\"comma,value\"", "/* post, */  // keep,\r\n\"next\":\"comma,value\"", false)]
    [InlineData("\"first\":1,", "// post,\r\n,", "\"next\":2", "\"first\":1,// post,\r\n\"next\":2", false)]
    [InlineData("\"first\":1 /* before, */ , /* preserve */ ", " // post,\n", "", "\"first\":1 /* before, */  /* preserve */  // post,\n", false)]
    [InlineData("\"first\":1, /* before, */ ", " /* post, */ ,", "", "\"first\":1, /* before, */  /* post, */ ", true)]
    public void RemovingStatuslinePreservesAllBytesExceptMemberAndSeparator(string prefix, string suffix,
        string next, string expected, bool bom)
    {
        using var files = new ServiceFiles();
        var (path, state, executable) = StatuslineFiles(files);
        File.WriteAllText(path, "{}");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        using var original = JsonDocument.Parse(File.ReadAllText(path));
        var member = "\"statusLine\" : " + original.RootElement.GetProperty("statusLine").GetRawText();
        var encoding = new UTF8Encoding(bom);
        File.WriteAllText(path, "{" + prefix + member + suffix + next + "}", encoding);

        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes("{" + expected + "}")), File.ReadAllBytes(path));
        using var parsed = JsonDocument.Parse(File.ReadAllText(path), new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        Assert.False(parsed.RootElement.TryGetProperty("statusLine", out _));
    }

    private static (string Path, string State, string Executable) StatuslineFiles(ServiceFiles files) =>
        (files.FilePath("settings.json"), files.FilePath("state"), files.FilePath("AiKeypad.exe"));

    private static (string Active, string Invocation, Guid Id) Records(string state)
    {
        var active = Path.Combine(state, "claude-statusline-active.json");
        var invocation = Assert.Single(Directory.GetFiles(state, "claude-statusline-*.json"), file => file != active);
        return (active, invocation, Guid.ParseExact(Path.GetFileNameWithoutExtension(invocation)["claude-statusline-".Length..], "N"));
    }
}
