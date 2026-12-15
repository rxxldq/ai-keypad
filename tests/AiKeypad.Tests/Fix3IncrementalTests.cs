using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

// Fix 6: a file truncated in place and rewritten past the old offset must be read again from its start.
public sealed class Fix3IncrementalTests
{
    private static string Json(object value) => JsonSerializer.Serialize(value);
    private static string Started(string turn) => Json(new { type = "event_msg", timestamp = DateTimeOffset.UtcNow.ToString("O"), payload = new { type = "task_started", turn_id = turn } });
    private static string Complete(string turn) => Json(new { type = "event_msg", timestamp = DateTimeOffset.UtcNow.ToString("O"), payload = new { type = "task_complete", turn_id = turn } });
    private static string Pad(string tag, int i) => Json(new { type = "response_item", timestamp = DateTimeOffset.UtcNow.ToString("O"), payload = new { type = "function_call_output", call_id = tag + i, output = new string('x', 300) } });
    // Same length as `length` or longer, different from any other tag in every byte region that matters.
    private static string Body(string turn, string tag, int minimumLength, bool complete = false)
    {
        var lines = new List<string> { Started(turn) }; var size = lines[0].Length + 1;
        for (var i = 0; size < minimumLength; i++) { lines.Add(Pad(tag, i)); size += lines[^1].Length + 1; }
        if (complete) lines.Add(Complete(turn));
        return string.Join("\n", lines) + "\n";
    }

    [Fact]
    public void TheFoldStartsOverWhenTheSameFileIsRewrittenPastItsOldOffset()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("rollout.jsonl");
        File.WriteAllText(path, Body("old-turn", "a", 20000));
        var transcript = new WorkTranscript(true);
        Assert.Equal("old-turn", transcript.Read(path, true, null, null, DateTimeOffset.UtcNow, default).Turn);
        var oldLength = new FileInfo(path).Length;
        File.WriteAllText(path, Body("new-turn", "b", (int)oldLength + 500));             // truncated in place, then grown beyond the old offset
        Assert.True(new FileInfo(path).Length >= oldLength);
        Assert.Equal("new-turn", transcript.Read(path, true, null, null, DateTimeOffset.UtcNow, default).Turn);
    }

    [Fact]
    public void ACheckpointIsNotRestoredForAFileRewrittenInPlace()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("rollout.jsonl"); var cache = f.FilePath("trace.json");
        File.WriteAllText(path, Body("old-turn", "a", 20000));
        var store = new TraceCheckpoints(cache); new WorkTranscript(true).Read(path, true, store, null, DateTimeOffset.UtcNow, default); store.Save(true);
        File.WriteAllText(path, Body("new-turn", "b", (int)new FileInfo(path).Length + 500));
        var trace = new WorkTranscript(true).Read(path, true, new TraceCheckpoints(cache), null, DateTimeOffset.UtcNow, default);
        Assert.Equal("new-turn", trace.Turn);
    }

    [Fact]
    public void TheConversationStatusReaderReadsARewrittenFileFromItsStart()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("rollout.jsonl"); var reader = new RolloutStatusReader();
        File.WriteAllText(path, Body("t1", "a", 8000, complete: true));
        Assert.Equal(ConversationStatus.Completed, reader.Read(path).Status);
        var oldLength = new FileInfo(path).Length;
        File.WriteAllText(path, Body("t2", "b", (int)oldLength + 300));
        Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
    }

    [Fact]
    public void IdleMemoryCacheRescansWhenTheTranscriptWasRewritten()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("t.jsonl");
        string Entry(string call) => Json(new { type = "assistant", timestamp = DateTimeOffset.UtcNow,
            message = new { content = new[] { new { type = "tool_use", name = "Bash", id = call, input = new { command = "codex exec -m fixture-model" } } } } }) + "\n";
        File.WriteAllText(path, Entry("before"));
        var scanner = new DispatchScanner(f.FilePath("cache.json"));
        Assert.Equal("before", Assert.Single(scanner.Read(path, default)).Call);
        File.WriteAllText(path, Entry("replacement"));
        Assert.Equal("replacement", Assert.Single(scanner.Cached(path)).Call);
        Assert.Equal("replacement", Assert.Single(scanner.Cached(path)).Call);
    }

    [Fact]
    public void TheDispatchScanSeesTheRewrittenFilesRecordsAndItsCheckpointDoesNotSurviveTheRewrite()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("t.jsonl"); var cache = f.FilePath("dispatch.json");
        string Entry(string call) => Json(new { type = "assistant", timestamp = DateTimeOffset.UtcNow, message = new { content = new[] { new { type = "tool_use", name = "Bash", id = call, input = new { command = "codex exec -m fixture-model" } } } } }) + "\n";
        string Filler(string tag) => string.Concat(Enumerable.Range(0, 30).Select(i => Json(new { type = "user", n = tag + i, pad = new string('y', 200) }) + "\n"));
        File.WriteAllText(path, Filler("a") + Entry("first"));
        var scanner = new DispatchScanner(cache);
        Assert.Equal("first", Assert.Single(scanner.Read(path, default)).Call); scanner.Save();
        var length = new FileInfo(path).Length;
        File.WriteAllText(path, Filler("b") + Filler("c") + Entry("second"));
        Assert.True(new FileInfo(path).Length >= length);
        Assert.Equal("second", Assert.Single(scanner.Read(path, default)).Call);               // same scanner
        Assert.Equal("second", Assert.Single(new DispatchScanner(cache).Read(path, default)).Call);   // after a restart
    }
}

// Fix 7: a cache that is valid JSON but structurally broken is dropped entry by entry and rebuilt, never thrown through.
public sealed class Fix3CorruptCacheTests
{
    private static string Json(object value) => JsonSerializer.Serialize(value);
    private static string Rollout(string turn) => string.Join("\n",
        Json(new { type = "event_msg", timestamp = DateTimeOffset.UtcNow.ToString("O"), payload = new { type = "task_started", turn_id = turn } }),
        Json(new { type = "turn_context", timestamp = DateTimeOffset.UtcNow.ToString("O"), payload = new { turn_id = turn, model = "gpt-6.1-sol", effort = "high" } })) + "\n";

    [Theory]
    [InlineData("Plan")] [InlineData("Spawns")] [InlineData("Outputs")] [InlineData("Turn")] [InlineData("Plan[null]")] [InlineData("Spawns[null]")]
    public void ABrokenTraceCheckpointIsDroppedAndTheFileIsReadAgain(string damage)
    {
        using var f = new ServiceFiles(); var path = f.FilePath("rollout.jsonl"); var cache = f.FilePath("trace.json");
        File.WriteAllText(path, Rollout("turn-1"));
        var store = new TraceCheckpoints(cache); new WorkTranscript(true).Read(path, true, store, null, DateTimeOffset.UtcNow, default); store.Save(true);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cache))!.AsObject();
        var state = root.First().Value!["State"]!.AsObject();
        switch (damage)
        {
            case "Plan[null]": state["Plan"] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode?)null); break;
            case "Spawns[null]": state["Spawns"] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode?)null); break;
            default: state[damage] = null; break;
        }
        File.WriteAllText(cache, root.ToJsonString());
        var trace = new WorkTranscript(true).Read(path, true, new TraceCheckpoints(cache), null, DateTimeOffset.UtcNow, default);
        Assert.Equal("turn-1", trace.Turn); Assert.Equal("gpt-6.1-sol", trace.Model);
    }

    [Fact]
    public void CorruptDispatchFieldsRebuildOnlyTheirOwnTranscript()
    {
        using var f = new ServiceFiles();
        var path = f.FilePath("invalid.jsonl"); var other = f.FilePath("valid.jsonl"); var cache = f.FilePath("dispatch.json");
        var thread = Guid.NewGuid().ToString("D");
        string Entry(string call) => Json(new { type = "assistant", timestamp = DateTimeOffset.UtcNow,
            message = new { content = new[] { new { type = "tool_use", name = "Bash", id = call, input = new { command = "codex exec resume " + thread } } } } }) + "\n";
        File.WriteAllText(path, Entry("invalid")); File.WriteAllText(other, Entry("valid"));
        var writer = new DispatchScanner(cache);
        writer.Read(path, default); writer.Read(other, default); writer.Save();
        var original = File.ReadAllText(cache);
        foreach (var field in new[] { "ThreadId", "Offset", "Time" })
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(original)!;
            var evidence = root["Items"]!.AsObject().Select(e => e.Value!["Evidence"]![0]!)
                .Single(e => (string?)e["Call"] == "invalid");
            evidence[field] = field == "Time" ? System.Text.Json.Nodes.JsonValue.Create(42) : null;
            File.WriteAllText(cache, root.ToJsonString());
            var reader = new DispatchScanner(cache);
            Assert.Equal("valid", Assert.Single(reader.Read(other, default)).Call);
            Assert.Equal(0, reader.BytesRead);
            Assert.Equal(thread, Assert.Single(reader.Read(path, default)).ThreadId);
            Assert.True(reader.BytesRead > 0);
        }
    }

    [Fact]
    public void ABrokenDispatchCacheEntryIsDroppedAndTheTranscriptIsScannedAgain()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("t.jsonl"); var cache = f.FilePath("dispatch.json");
        File.WriteAllText(path, Json(new { type = "assistant", timestamp = DateTimeOffset.UtcNow, message = new { content = new[] { new { type = "tool_use", name = "Bash", id = "call-1", input = new { command = "codex exec -m fixture-model" } } } } }) + "\n");
        var scanner = new DispatchScanner(cache); Assert.Single(scanner.Read(path, default)); scanner.Save();
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(cache))!.AsObject();
        var entry = root["Items"]!.AsObject().First().Value!.AsObject();
        entry["Evidence"] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode?)null);
        File.WriteAllText(cache, root.ToJsonString());
        Assert.Equal("call-1", Assert.Single(new DispatchScanner(cache).Read(path, default)).Call);
        entry["Evidence"] = null; File.WriteAllText(cache, root.ToJsonString());
        Assert.Equal("call-1", Assert.Single(new DispatchScanner(cache).Read(path, default)).Call);
    }
}

// Fix 8: the half-written last record is read once, not again by every consumer of the same file.
public sealed class Fix3PartialLineTests
{
    private static string Json(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public void AGrowingUnterminatedRecordIsNotReadAgainByTheDispatchScan()
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName; var missing = f.FilePath("missing");
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllText(transcript, Json(new { type = "user", uuid = "turn", timestamp = DateTimeOffset.UtcNow, message = new { content = "go" } }) + "\n");
        File.WriteAllText(Path.Combine(metadata, "local_m.json"), Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = DateTimeOffset.UtcNow }));
        var collector = new WorkMonitorCollector(new(missing, metadata, missing, f.FilePath("projects"), missing, missing));
        string Chunk(int bytes) => new('p', bytes);
        File.AppendAllText(transcript, "{\"type\":\"assistant\",\"pad\":\"" + Chunk(100_000));
        collector.Read();
        var transcriptBefore = collector.TranscriptBytesRead; var dispatchBefore = collector.DispatchBytesRead;
        File.AppendAllText(transcript, Chunk(50_000));
        File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddSeconds(1));
        collector.Read();
        var transcriptRead = collector.TranscriptBytesRead - transcriptBefore; var dispatchRead = collector.DispatchBytesRead - dispatchBefore;
        Assert.True(transcriptRead <= 60_000, "fold read " + transcriptRead);
        Assert.True(dispatchRead <= 60_000, "dispatch scan read " + dispatchRead);
    }
}

// Fix 9: an idle manager keeps the ownership it already proved; only the scanning of its old file stops.
public sealed class Fix3IdleOwnershipTests
{
    private static string Json(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public void CachedDispatchEvidenceStillReachesGroupingAfterThirtyIdleMinutes()
    {
        using var f = new ServiceFiles();
        var cli = Guid.NewGuid().ToString("D"); var thread = Guid.NewGuid().ToString("D");
        var metadata = Directory.CreateDirectory(f.FilePath("metadata")).FullName; var missing = f.FilePath("missing");
        var transcript = Path.Combine(Directory.CreateDirectory(f.FilePath("projects/P")).FullName, cli + ".jsonl");
        File.WriteAllLines(transcript, [
            Json(new { type = "user", uuid = "turn", timestamp = DateTimeOffset.UtcNow, message = new { content = "go" } }),
            Json(new { type = "assistant", timestamp = DateTimeOffset.UtcNow, message = new { content = new[] { new { type = "tool_use", name = "Bash", id = "call-1", input = new { command = "codex exec resume " + thread + " -m m" } } } } })]);
        var meta = Path.Combine(metadata, "local_m.json");
        File.WriteAllText(meta, Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = DateTimeOffset.UtcNow }));
        var paths = new WorkMonitorPaths(missing, metadata, missing, f.FilePath("projects"), missing, missing) { DispatchCache = f.FilePath("dispatch.json"), TraceCache = f.FilePath("trace.json") };
        var collector = new WorkMonitorCollector(paths);
        Assert.Equal(thread, Assert.Single(Assert.Single(collector.Read().Tasks).Dispatches).ThreadId);
        collector.Flush();
        // Thirty-one minutes later: metadata and the file itself are old.
        File.WriteAllText(meta, Json(new { sessionId = "m", cliSessionId = cli, lastActivityAt = DateTimeOffset.UtcNow.AddMinutes(-31) }));
        File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddMinutes(-31));
        var scanned = collector.DispatchBytesRead;
        Assert.Equal(thread, Assert.Single(Assert.Single(collector.Read().Tasks).Dispatches).ThreadId);
        Assert.Equal(scanned, collector.DispatchBytesRead);                              // nothing was scanned again
        var restarted = new WorkMonitorCollector(paths);
        Assert.Equal(thread, Assert.Single(Assert.Single(restarted.Read().Tasks).Dispatches).ThreadId);
        Assert.Equal(0, restarted.DispatchBytesRead);
    }
}
