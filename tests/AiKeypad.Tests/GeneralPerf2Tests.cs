using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

// General perf 2: a missing file is stamped without a full resolution, and a file whose timestamp has not changed
// is not opened again. Every open still performs the complete check.
public sealed class GeneralPerf2Tests : IDisposable
{
    private readonly ServiceFiles f = new();
    private readonly List<string> _links = [];
    public void Dispose()
    {
        SafeFiles.OpenLog = null;
        foreach (var link in _links) if (Directory.Exists(link)) Directory.Delete(link);
        f.Dispose();
    }
    private void Junction(string link, string target)
    {
        _links.Add(link);
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit(); Assert.Equal(0, process.ExitCode);
    }
    private static void Age(string path) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-2));
    private static string Event(string type, string turn = "turn") => JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow.ToString("O"), type = "event_msg", payload = new { type, turn_id = turn } }) + "\n";
    private static int Opened(string path) => SafeFiles.OpenLog!.Count(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
    private static string UseLine(string cwd, string call) => JsonSerializer.Serialize(new
    {
        type = "assistant", timestamp = DateTimeOffset.UtcNow, cwd,
        message = new { content = new[] { new { type = "tool_use", id = call, name = "Bash", input = new { command = "codex exec -m gpt-6.1-sol card.md" } } } }
    }) + "\n";

    [Fact]
    public void MissingFilesAreStampedWithoutAFullResolutionAndTheParentIsResolvedOnce()
    {
        var dir = Directory.CreateDirectory(f.FilePath("none")).FullName;
        var cache = new StampParentCache();
        SafeFiles.FullChecks = 0;
        for (var i = 0; i < 1000; i++)
        {
            var path = Path.Combine(dir, $"n{i}.jsonl");
            Assert.Throws<FileNotFoundException>(() => SafeFiles.LocalStampFile(path, cache: cache));
            Assert.Equal("missing", LocalStamp.File(path));
        }
        Assert.Equal(1, cache.Resolutions);
        Assert.Equal(0, SafeFiles.FullChecks);
    }

    [Fact]
    public void AMissingFileInsideAMissingDirectoryStillFailsLikeBefore()
    {
        var path = f.FilePath("nodir") + @"\x.jsonl";
        var expected = Assert.ThrowsAny<IOException>(() => SafeFiles.LocalFile(path));
        Assert.Equal(expected.GetType(), Assert.ThrowsAny<IOException>(() => SafeFiles.LocalStampFile(path, cache: new StampParentCache())).GetType());
        Assert.Equal("missing", LocalStamp.File(path));
    }

    [Fact]
    public void RolloutReaderDoesNotOpenAnUnchangedFileAndStillFollowsChanges()
    {
        var path = f.FilePath("rollout.jsonl"); var reader = new RolloutStatusReader();
        File.WriteAllText(path, Event("task_started")); Age(path);
        Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
        SafeFiles.OpenLog = [];
        Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
        Assert.Equal(0, Opened(path));
        File.AppendAllText(path, Event("task_complete"));
        Assert.Equal(ConversationStatus.Completed, reader.Read(path).Status);
        Assert.Equal(1, Opened(path));
        File.Delete(path); File.WriteAllText(path, Event("task_started", "new"));
        Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);                 // a replacement is read from its start
        File.Delete(path);
        Assert.ThrowsAny<IOException>(() => reader.Read(path));                             // a deleted file is unavailable as before
    }

    [Fact]
    public void RolloutReaderRefusesAFileThatBecameALinkOnceItsTimestampChanged()
    {
        var a = Directory.CreateDirectory(f.FilePath("a")).FullName; var b = Directory.CreateDirectory(f.FilePath("b")).FullName;
        var path = Path.Combine(a, "r.jsonl"); var reader = new RolloutStatusReader();
        File.WriteAllText(path, Event("task_started")); Age(path);
        Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
        File.Delete(path); Junction(path, b);
        Assert.ThrowsAny<Exception>(() => reader.Read(path));
    }

    [Fact]
    public void DispatchCachedDoesNotReopenAnUnchangedTranscript()
    {
        var path = f.FilePath("t.jsonl"); File.WriteAllText(path, UseLine(f.Root, "c1")); Age(path);
        var scanner = new DispatchScanner();
        Assert.Single(scanner.Read(path, default));
        SafeFiles.OpenLog = [];
        Assert.Single(scanner.Cached(path, default));                // the first check after a read verifies the file
        var verified = Opened(path);
        Assert.Single(scanner.Cached(path, default));
        Assert.Single(scanner.Cached(path, default));
        Assert.Equal(verified, Opened(path));
        File.Delete(path); File.WriteAllText(path, UseLine(f.Root, "c2") + UseLine(f.Root, "c3")); Age(path);   // replaced by a different file
        Assert.Equal(2, scanner.Cached(path, default).Count);
        Assert.True(Opened(path) > verified);
        File.Delete(path);
        Assert.ThrowsAny<IOException>(() => scanner.Cached(path, default));
    }

    private (WorkMonitorCollector Collector, string Transcript, string Routing, string Cli) Collector(string? model = null)
    {
        var root = Directory.CreateDirectory(f.FilePath("work")).FullName;
        var cli = Guid.NewGuid().ToString("D"); var old = DateTimeOffset.UtcNow.AddHours(-3);
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllLines(transcript, [JsonSerializer.Serialize(new { type = "user", uuid = "turn", timestamp = old, message = new { content = "go" } }), UseLine(root, "call-1").TrimEnd()]);
        Age(transcript);
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), JsonSerializer.Serialize(new { sessionId = "m", cliSessionId = cli, cwd = root, lastActivityAt = old }));
        var routing = f.FilePath("routes.jsonl");
        File.WriteAllText(routing, JsonSerializer.Serialize(new { projectRoot = "P", taskId = "same", phaseId = "one", kind = "implementation", time = "2026-12-12T01:00:00Z", decision = new { dispatchAllowed = true, executor = "codex", model = "gpt-6.2-sol", reasoningEffort = "high" } }) + "\n"); Age(routing);
        var missing = f.FilePath("missing");
        var paths = new WorkMonitorPaths(missing, metadata, f.FilePath("runtime"), f.FilePath("projects"), missing, routing);
        return (new WorkMonitorCollector(paths, _ => true), transcript, routing, cli);
    }

    [Fact]
    public void TraceAndRoutesAreNotOpenedAgainWhileTheirFilesAreUnchanged()
    {
        var (collector, transcript, routing, _) = Collector();
        collector.Read();
        var reads = collector.TraceReads; Assert.True(reads > 0);
        SafeFiles.OpenLog = [];
        collector.Read(); collector.Read();
        Assert.Equal(reads, collector.TraceReads);
        Assert.Equal(0, Opened(transcript));
        Assert.Equal(0, Opened(routing));
    }

    [Fact]
    public void TraceReadsAgainWhenTheTranscriptChangesOrIsReplacedAndReportsADeletedOneAsUnavailable()
    {
        var (collector, transcript, _, _) = Collector();
        collector.Read(); var reads = collector.TraceReads;
        File.AppendAllText(transcript, UseLine(f.Root, "call-2"));
        collector.Read();
        Assert.True(collector.TraceReads > reads);
        reads = collector.TraceReads;
        File.Delete(transcript); File.WriteAllText(transcript, UseLine(f.Root, "call-9")); Age(transcript);
        collector.Read();
        Assert.True(collector.TraceReads > reads);
        File.Delete(transcript);
        Assert.Contains(collector.Read().Notices, n => n.Contains("transcript 缺失或不唯一"));
    }
}
