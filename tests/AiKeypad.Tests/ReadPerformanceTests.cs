using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Xunit.Abstractions;

namespace AiKeypad.Tests;

public sealed class ReadPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task EqualWorkSnapshotsPublishOnlyOnce()
    {
        using var f = new ServiceFiles();
        var missing = f.FilePath("missing");
        await using var service = new WorkMonitorService(new(missing, missing, missing, missing, missing, missing));
        var events = 0;
        service.Changed += _ => events++;
        await service.RefreshAsync();
        await service.RefreshAsync();
        Assert.Equal(1, events);
    }

    [Fact]
    public void MeasureOutputContainsOnlyCounters()
    {
        using var buffer = new MemoryStream();
        var measurements = new ReadMetrics();
        measurements.Register("project.Codex");
        using (measurements.Track("conversation.Claude")) measurements.Render();
        Measurement.Write(buffer, measurements);
        using var json = JsonDocument.Parse(buffer.ToArray());
        Assert.Equal(new[] { "sources", "renderCount" }, json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, json.RootElement.GetProperty("renderCount").GetInt32());
        var sources = json.RootElement.GetProperty("sources").EnumerateArray().ToArray();
        Assert.Equal(new[] { "source", "rounds", "milliseconds" }, sources[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, sources[0].GetProperty("rounds").GetInt32());
        Assert.Equal(0, sources[1].GetProperty("rounds").GetInt32());
    }

    [Fact]
    public void HeadlessMeasurementExercisesServicesAndCountsPanelRenders()
    {
        using var f = new ServiceFiles();
        var missing = f.FilePath("missing");
        var metrics = new ReadMetrics();
        var quota = new QuotaService(f.Json("quota.json", new { }), new NoRunner());
        var conversations = new ConversationService([new ClaudeConversationSource(f.Root, missing)]);
        PresentationTests.Sta(() => Measurement.Run(1, new PanelSettings(), metrics, conversations,
            new(missing, missing, missing, missing, missing, missing), quota));
        Assert.True(metrics.Renders > 0);
        Assert.Contains(metrics.Snapshot(), e => e.Source == "conversation.Claude" && e.Rounds > 0);
        Assert.Contains(metrics.Snapshot(), e => e.Source == "work.Claude" && e.Rounds > 0);
        Assert.Contains(metrics.Snapshot(), e => e.Source == "quota.snapshot" && e.Rounds == 1);
    }

    [Fact]
    public void CodexRolloutAppendDoesNotQueryAnUnchangedDatabase()
    {
        using var f = new ServiceFiles();
        var rollout = f.FilePath("rollout.jsonl");
        File.WriteAllText(rollout, """{"type":"event_msg","payload":{"type":"task_started","turn_id":"t"}}""" + "\n");
        var path = f.Database("codex.sqlite", $"CREATE TABLE threads(id,title,source,archived,rollout_path,recency_at_ms);" +
            $"INSERT INTO threads VALUES ('fixture','','cli',0,'{rollout}',1);");
        var source = new CodexConversationSource(path);
        Assert.Equal(ConversationStatus.Running, Assert.Single(source.Read().Items).Status);
        var stamp = LocalStamp.Database(path);
        var db = f.Lock(path);
        try
        {
            Assert.Equal(stamp, LocalStamp.Database(path));
            File.AppendAllText(rollout, """{"type":"event_msg","payload":{"type":"turn_aborted","turn_id":"t"}}""" + "\n");
            Assert.Equal(ConversationStatus.Idle, Assert.Single(source.Read().Items).Status);
        }
        finally { _ = ServiceFiles.Close(db); }
    }

    [Fact]
    public async Task SourceRoundTimingsWithActiveTranscriptAndStableDatabases()
    {
        using var f = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var recent = now.ToUnixTimeMilliseconds();
        var cli = Guid.NewGuid().ToString("D");
        var meta = Directory.CreateDirectory(f.FilePath("metadata")).FullName;
        var live = Directory.CreateDirectory(f.FilePath("runtime")).FullName;
        var projects = Directory.CreateDirectory(f.FilePath("projects/repo")).Parent!.FullName;
        var claude = Path.Combine(projects, "repo", cli + ".jsonl");
        var codex = f.FilePath("rollout.jsonl");
        File.WriteAllText(Path.Combine(meta, "local_fixture.json"), JsonSerializer.Serialize(new
        { sessionId = "manager", cliSessionId = cli, cwd = f.Root, lastActivityAt = now }));
        File.WriteAllText(Path.Combine(live, "fixture.json"), JsonSerializer.Serialize(new { sessionId = cli, pid = 42, status = "busy" }));
        var claudeEvent = JsonSerializer.Serialize(new { type = "assistant", timestamp = now, message = new { model = "claude-opus-5-5", content = Array.Empty<object>() } }) + "\n";
        var codexEvent = JsonSerializer.Serialize(new { type = "response_item", timestamp = now, payload = new { type = "function_call", name = "tool" } }) + "\n";
        var codexStart = JsonSerializer.Serialize(new { type = "event_msg", timestamp = now, payload = new { type = "task_started", turn_id = "t" } }) + "\n";
        File.WriteAllText(claude, JsonSerializer.Serialize(new { type = "user", timestamp = now, uuid = "u", message = new { content = "fixture" } }) + "\n" + string.Concat(Enumerable.Repeat(claudeEvent, 4200)));
        File.WriteAllText(codex, codexStart + string.Concat(Enumerable.Repeat(codexEvent, 4200)));
        var codexDb = f.Database("codex.sqlite", $"""
            CREATE TABLE threads(id,title,name,cwd,model,reasoning_effort,source,rollout_path,recency_at_ms,archived);
            CREATE TABLE thread_spawn_edges(parent_thread_id,child_thread_id,status);
            CREATE TABLE projects(id,name);
            CREATE TABLE project_roots(project_id,path);
            INSERT INTO threads VALUES ('fixture','','','{f.Root}','','','cli','{codex}',{recent},0);
            INSERT INTO projects VALUES ('p','fixture');
            """);
        var nimDb = f.Database("nim.sqlite", """
            CREATE TABLE ai_sessions(id,title,provider,model,agent_role,created_by_session_id,parent_session_id,provider_session_id,status,last_activity,workspace_id,is_archived);
            INSERT INTO ai_sessions VALUES ('fixture','','unknown','','','','','', 'running',1,'workspace',0);
            """);
        var settings = f.Json("nimbalyst.json", new { recent = new { workspaces = new[] { f.Root } } });
        var store = new ProjectsStore(f.Json("projects.json", new { projects = Array.Empty<object>() }));
        var quotaFile = f.Json("quota.json", new { claude = new { five_hour = 10, resets = new { five_hour = now.AddHours(1).ToUnixTimeSeconds() } } });
        var routes = f.FilePath("route.jsonl");
        File.WriteAllText(routes, "{\n");
        var metrics = new ReadMetrics();
        var collector = new WorkMonitorCollector(new(codexDb, meta, live, projects, nimDb, routes), _ => true, metrics);
        var catalog = new ProjectCatalog(codexDb, nimDb, settings, store, meta) { Metrics = metrics };
        var quota = new QuotaService(quotaFile, new NoRunner(), () => now);
        var conversations = new IConversationSource[] { new ClaudeConversationSource(meta, live, _ => true), new CodexConversationSource(codexDb), new NimbalystConversationSource(nimDb) };
        var elapsed = Stopwatch.StartNew();
        for (var round = 0; round < 24; round++)
        {
            if (round % 2 == 1) { File.AppendAllText(claude, claudeEvent); File.AppendAllText(codex, codexEvent); }
            var previousBytes = collector.TranscriptBytesRead;
            foreach (var source in conversations)
            {
                using var sample = metrics.Track("conversation." + source.App);
                Assert.False(source.Read().Unavailable);
            }
            using (metrics.Track("project.total")) Assert.Empty((await catalog.RefreshAsync()).Unavailable);
            using (metrics.Track("quota.snapshot")) Assert.Equal(2, (await quota.ReadAsync()).Accounts.Length);
            Assert.Equal(3, collector.Read().Tasks.Count);
            if (round > 0)
                Assert.Equal(round % 2 == 1 ? System.Text.Encoding.UTF8.GetByteCount(claudeEvent + codexEvent) : 0,
                    collector.TranscriptBytesRead - previousBytes);
        }
        foreach (var entry in metrics.Snapshot())
            output.WriteLine($"{entry.Source} rounds={entry.Rounds} ms={entry.Milliseconds:F2}");
        output.WriteLine($"fixture_total_ms={elapsed.Elapsed.TotalMilliseconds:F2}");
    }

    private sealed class NoRunner : IQuotaRefreshRunner
    {
        public Task<bool> RunAsync(bool manual, CancellationToken cancellationToken) => throw new InvalidOperationException("Read-only fixture");
    }
}
