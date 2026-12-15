using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

// Fix 4: a task card's heading is read from the card when needed and never written to the machine's disk cache.
public sealed class Fix3PrivacyTests
{
    private const string Marker = "PRIVATE-CARD-HEADING-7731";
    private static string UseLine(string cwd, string command, string call = "tool-1") => JsonSerializer.Serialize(new
    {
        type = "assistant", timestamp = DateTimeOffset.UtcNow, cwd,
        message = new { content = new[] { new { type = "tool_use", id = call, name = "Bash", input = new { command } } } }
    });

    [Fact]
    public void CardHeadingNeverReachesTheDispatchOrTraceCacheAndIsRestoredFromTheRecordOffset()
    {
        using var f = new ServiceFiles();
        var root = Directory.CreateDirectory(f.FilePath("work")).FullName;
        File.WriteAllText(Path.Combine(root, "card.md"), "# 任务卡 9：" + Marker + "\nbody");
        var cli = Guid.NewGuid().ToString("D");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllLines(transcript, [
            JsonSerializer.Serialize(new { type = "user", uuid = "turn", timestamp = DateTimeOffset.UtcNow, message = new { content = "go" } }),
            UseLine(root, "codex exec -m gpt-6.1-sol card.md")]);
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), JsonSerializer.Serialize(new { sessionId = "m", cliSessionId = cli, cwd = root, lastActivityAt = DateTimeOffset.UtcNow }));
        var cache = Directory.CreateDirectory(f.FilePath("localappdata")).FullName; var missing = f.FilePath("missing");
        var paths = new WorkMonitorPaths(missing, metadata, missing, f.FilePath("projects"), missing, missing)
        { DispatchCache = Path.Combine(cache, "dispatch-cache.json"), TraceCache = Path.Combine(cache, "trace-cache.json") };
        var first = new WorkMonitorCollector(paths, _ => true);
        Assert.Equal(Marker, Assert.Single(Assert.Single(first.Read().Tasks).Dispatches).What);
        first.Flush();
        Assert.True(File.Exists(paths.DispatchCache));
        foreach (var file in Directory.EnumerateFiles(cache, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(Marker, File.ReadAllText(file));
        var second = new WorkMonitorCollector(paths, _ => true);
        Assert.Equal(Marker, Assert.Single(Assert.Single(second.Read().Tasks).Dispatches).What);   // read back through the offset
    }

    [Fact]
    public void ACacheWrittenByAnOlderFormatIsDeletedAndRebuilt()
    {
        using var f = new ServiceFiles();
        var transcript = f.FilePath("t.jsonl"); File.WriteAllText(transcript, UseLine(f.Root, "codex exec -m m") + "\n");
        var cache = f.FilePath("dispatch-cache.json");
        File.WriteAllText(cache, JsonSerializer.Serialize(new Dictionary<string, object> { [new string('A', 64)] = new { Identity = new { }, Offset = 0, Length = 0, Evidence = new[] { new { Call = "x", What = Marker } } } }));
        var scanner = new DispatchScanner(cache);
        Assert.Single(scanner.Read(transcript, default));
        Assert.False(File.Exists(cache));                         // removed at load, before any new save
        scanner.Save();
        Assert.DoesNotContain(Marker, File.ReadAllText(cache));
        Assert.Contains("\"Version\"", File.ReadAllText(cache));
    }

    [Theory]
    [InlineData("old", false)]
    [InlineData("invalid JSON", false)]
    [InlineData("oversize", false)]
    [InlineData("current", true)]
    public async Task WorkMonitorStartupChecksBothCachesWithoutAnyConversationRecords(string kind, bool keep)
    {
        using var f = new ServiceFiles();
        var missing = f.FilePath("missing");
        var dispatch = f.FilePath("dispatch-cache.json");
        var trace = f.FilePath("trace-checkpoints.json");
        switch (kind)
        {
            case "old":
                File.WriteAllText(dispatch, """{"Version":1,"Items":{}}""");
                File.WriteAllText(trace, JsonSerializer.Serialize(new Dictionary<string, object>
                { [new string('A', 64)] = new { Version = 2 } }));
                break;
            case "oversize":
                foreach (var name in new[] { dispatch, trace })
                {
                    using var file = File.Create(name);
                    file.SetLength(16 * 1024 * 1024 + 1);
                }
                break;
            case "current":
                File.WriteAllText(dispatch, JsonSerializer.Serialize(new { Version = DispatchScanner.CacheVersion, Items = new Dictionary<string, object>() }));
                File.WriteAllText(trace, "{}");
                break;
            default:
                File.WriteAllText(dispatch, "{");
                File.WriteAllText(trace, "{");
                break;
        }
        var paths = new WorkMonitorPaths(missing, missing, missing, missing, missing, missing)
        { DispatchCache = dispatch, TraceCache = trace };
        await using var service = new WorkMonitorService(paths);
        Assert.Equal((keep, keep), (File.Exists(dispatch), File.Exists(trace)));
    }
}

// Fix 3: a path taken from a record may not lead outside the project or off this machine.
public sealed class PathBoundaryTests : IDisposable
{
    public void Dispose() { Cleanup(); f.Dispose(); }
    private readonly ServiceFiles f = new();
    private readonly List<string> Links = [];
    // Removing a junction (not its target) before the fixture folder is deleted.
    private void Cleanup() { foreach (var link in Links) if (Directory.Exists(link)) Directory.Delete(link); Links.Clear(); }
    private void Junction(string link, string target)
    {
        Links.Add(link);
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit(); Assert.Equal(0, process.ExitCode);
    }
    private static string Heading(string cwd, string text = "card.md") =>
        DispatchReader.Parse("codex exec -m m " + text, cwd, "call", DateTimeOffset.UtcNow)!.What;

    [Theory]
    [InlineData(@"\\server\share\project")] [InlineData(@"\\?\C:\Example\project")] [InlineData(@"\\.\C:\Example\project")] [InlineData(@"\\?\UNC\server\share")]
    [InlineData(@"\\localhost\C$\project")] [InlineData("//server/share/project")]
    public void NetworkAndDevicePathsAreNeverLocalRoots(string path) => Assert.False(SafeFiles.IsLocalAbsolute(path));

    [Fact]
    public void MappedNetworkDrivesAreRefusedAndLocalOnesAccepted()
    {
        Assert.False(SafeFiles.IsLocalAbsolute(@"C:\Example\project", _ => DriveType.Network));
        Assert.False(SafeFiles.IsLocalAbsolute(@"C:\Example\project", _ => DriveType.Unknown));
        Assert.True(SafeFiles.IsLocalAbsolute(@"C:\Example\project", _ => DriveType.Fixed));
        Assert.False(SafeFiles.IsLocalAbsolute(@"relative\project"));
    }

    [Fact]
    public void FileReachedThroughAJunctionOutsideTheRootIsNotRead()
    {
        var root = Directory.CreateDirectory(f.FilePath("project")).FullName; var outside = Directory.CreateDirectory(f.FilePath("outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "card.md"), "# 任务卡 1：外部标题");
        File.WriteAllText(Path.Combine(root, "card.md"), "# 任务卡 1：内部标题");
        Junction(Path.Combine(root, "link"), outside);
        Assert.Equal("内部标题", Heading(root));
        Assert.Equal("", Heading(root, "link/card.md"));
        // The root itself reached through a junction: files that really are inside it still read, links inside it still do not.
        var alias = f.FilePath("alias"); Junction(alias, root);
        Assert.Equal("内部标题", Heading(alias));
        Assert.Equal("", Heading(alias, "link/card.md"));
    }

    [Fact]
    public void OpenUnderRefusesFilesWhoseFinalPathLeavesTheRoot()
    {
        var root = Directory.CreateDirectory(f.FilePath("project")).FullName; var outside = Directory.CreateDirectory(f.FilePath("outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "route.json"), "{}"); File.WriteAllText(Path.Combine(root, "route.json"), "{}");
        Junction(Path.Combine(root, "link"), outside);
        using (var inside = SafeFiles.OpenUnder(root, "route.json", ".json")) Assert.NotNull(inside);
        Assert.Null(SafeFiles.OpenUnder(root, @"link\route.json", ".json"));
        Assert.Null(SafeFiles.OpenUnder(root, Path.Combine(outside, "route.json"), ".json"));   // an absolute path outside
        Assert.Null(SafeFiles.OpenUnder(root, "route.json", ".md"));
        Assert.Null(SafeFiles.OpenUnder(@"\\server\share", "route.json", ".json"));
    }

    [Fact]
    public void RejectedProjectPathsNeverReachProjectDiscovery()
    {
        var unavailable = Enumerable.Range('A', 26).Select(i => (char)i)
            .Except(Environment.GetLogicalDrives().Select(path => path[0])).First();
        var link = f.FilePath("project-link");
        Junction(link, Directory.CreateDirectory(f.FilePath("local-target")).FullName);
        Assert.NotNull(ClaudeProjects.ProjectPath(link));
        Directory.Delete(f.FilePath("local-target"));
        Assert.Null(ClaudeProjects.ProjectPath(link));
        Assert.Null(ClaudeProjects.ProjectPath(unavailable + @":\project"));
        Assert.Null(ClaudeProjects.ProjectPath(@"\\server\share\project"));
    }

    [Fact]
    public void WorktreeCommondirThroughALinkOrNetworkPathIsNotFollowed()
    {
        var repo = Directory.CreateDirectory(f.FilePath("repo")).FullName; var git = Directory.CreateDirectory(Path.Combine(repo, ".git")).FullName;
        var gitdir = Directory.CreateDirectory(Path.Combine(git, "worktrees", "w")).FullName; File.WriteAllText(Path.Combine(gitdir, "commondir"), "../..");
        var tree = Directory.CreateDirectory(f.FilePath("tree")).FullName; File.WriteAllText(Path.Combine(tree, ".git"), "gitdir: " + gitdir);
        Assert.Equal(repo, ClaudeProjects.ProjectPath(tree), ignoreCase: true);
        var network = Directory.CreateDirectory(f.FilePath("tree2")).FullName; File.WriteAllText(Path.Combine(network, ".git"), @"gitdir: \\server\share\repo\.git\worktrees\w");
        Assert.Equal(network, ClaudeProjects.ProjectPath(network), ignoreCase: true);
        var outside = Directory.CreateDirectory(f.FilePath("outside")).FullName; File.WriteAllText(Path.Combine(outside, "commondir"), "../repo/.git");
        var linked = Directory.CreateDirectory(f.FilePath("tree3")).FullName; Junction(Path.Combine(linked, "g"), outside);
        File.WriteAllText(Path.Combine(linked, ".git"), "gitdir: " + Path.Combine(linked, "g"));
        // gitdir is its own root; a link inside the worktree that resolves elsewhere is still a local directory, so only
        // the final location is used and the worktree never resolves to a network path.
        Assert.True(SafeFiles.IsLocalAbsolute(ClaudeProjects.ProjectPath(linked)));
    }
}
