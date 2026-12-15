using System.IO;
using System.Text.Json;
using AiKeypad;

namespace AiKeypad.Tests;

public sealed class ProjectUiTests
{
    private sealed class Desktop : IDesktopActions
    {
        internal readonly List<string> Copies = [], Links = [];
        public Task CopyTextAsync(string text) { Copies.Add(text); return Task.CompletedTask; }
        public Task OpenLinkAsync(string link) { Links.Add(link); return Task.CompletedTask; }
        public Task<bool> FocusExistingAsync(TargetApp app) => Task.FromResult(true);
    }
    [Theory]
    [InlineData(nameof(TargetApp.Claude))] [InlineData(nameof(TargetApp.Codex))] [InlineData(nameof(TargetApp.Nimbalyst))]
    public async Task EmptyProjectInputPreservesClipboardAndDoesNotClaimPrefill(string appName)
    {
        var app = TargetApp.ReadStored(appName);
        var desktop = new Desktop(); var result = await new OpenActionService(desktop).OpenProjectAsync(app, "", new(app, "id", "虚构项目", [], null, default, false));
        Assert.True(result.Success); Assert.Empty(desktop.Copies); Assert.DoesNotContain("已复制", result.Status); Assert.DoesNotContain("已预填", result.Status);
        Assert.Single(desktop.Links);
        if (app == TargetApp.Nimbalyst) Assert.Equal("在列表里选「虚构项目」", result.Status);
        if (app == TargetApp.Claude) Assert.Contains("可拖进", result.Status);
    }
    [Fact]
    public void ClaudeDiscoveryCachesMetadataMergesManualNameAndResolvesWorktrees()
    {
        using var f = new ServiceFiles(); var metadata = f.FilePath("metadata"); Directory.CreateDirectory(metadata);
        var repo = f.FilePath("repo"); Directory.CreateDirectory(repo);
        var tree = f.FilePath("tree"); Directory.CreateDirectory(tree);
        var gitdir = Path.Combine(repo, ".git", "worktrees", "tree"); Directory.CreateDirectory(gitdir);
        File.WriteAllText(Path.Combine(tree, ".git"), "gitdir: " + gitdir); File.WriteAllText(Path.Combine(gitdir, "commondir"), "../..");
        var scratch = f.FilePath("scratch-workspaces"); Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(metadata, "local_one.json"), JsonSerializer.Serialize(new { sessionId = "one", cwd = tree, lastActivityAt = "2026-12-13T10:00:00Z" }));
        File.WriteAllText(Path.Combine(metadata, "local_two.json"), JsonSerializer.Serialize(new { sessionId = "two", cwd = scratch }));
        var source = new ClaudeProjects(metadata); var discovered = Assert.Single(source.Read()); Assert.Equal(repo, discovered.Path); Assert.Equal(repo, discovered.Id);
        Assert.Equal(discovered, Assert.Single(source.Read()));
        var merged = Assert.Single(ClaudeProjects.Merge([new(TargetApp.Claude, "manual", "手填名称", [], repo, default, true)], [discovered]));
        Assert.Equal("手填名称", merged.Name); Assert.Equal(discovered.LastUsed, merged.LastUsed);
        var localMetadata = Path.Combine(metadata, "local_one.json");
        var metadataWrite = File.GetLastWriteTimeUtc(localMetadata);
        File.WriteAllText(localMetadata, JsonSerializer.Serialize(new { sessionId = "one", cwd = repo, lastActivityAt = "2026-12-14T10:00:00Z" }));
        File.SetLastWriteTimeUtc(localMetadata, metadataWrite.AddSeconds(2));
        Assert.True(Assert.Single(source.Read()).LastUsed > discovered.LastUsed);
        Assert.Null(ClaudeProjects.ProjectPath(Path.GetPathRoot(repo))); Assert.Null(ClaudeProjects.ProjectPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    }
    [Fact]
    public void ForcedDetailDoesNotChangeRememberedChoiceAndRelativeUnknownStaysEmpty()
    {
        var mode = new WorkMode(false); mode.Open(true); Assert.True(mode.Detail); Assert.False(mode.Saved); mode.Open(false); Assert.False(mode.Detail);
        mode.Select(true); mode.Open(false); Assert.True(mode.Detail); Assert.True(mode.Saved);
        Assert.Equal("", PanelPresentation.Relative(DateTimeOffset.MinValue, DateTimeOffset.Now));
        Assert.True(new ProjectEntry(TargetApp.Claude, "id", "Untitled", [], null, default, false).IsUntitled);
    }
}
