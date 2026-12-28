using System.IO;
using System.Collections.Immutable;
using System.Text.Json;

namespace AiKeypad.Tests;

public class ConversationServiceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T03:00:00Z");
    [Theory]
    [InlineData("busy", true, ConversationStatus.Running)]
    [InlineData("waiting_for_input", true, ConversationStatus.Waiting)]
    [InlineData("new_future_status", true, ConversationStatus.Idle)]
    [InlineData("busy", false, ConversationStatus.Idle)]
    public void ClaudeUsesOnlyLiveRuntimeStatusAndNeverOpensKeys(string status, bool alive, ConversationStatus expected)
    {
        using var files = new ServiceFiles(); var runtime = files.FilePath("runtime"); Directory.CreateDirectory(runtime);
        files.Json("local_metadata.json", new { sessionId = "local_" + Guid.NewGuid(), cliSessionId = "cli", title = "虚构会话", lastActivityAt = Now.ToString("O") });
        File.WriteAllText(Path.Combine(runtime, "live.json"), JsonSerializer.Serialize(new { sessionId = "cli", hostSessionId = "host", pid = 123, status, statusUpdatedAt = Now.ToString("O") }));
        using var key = new FileStream(Path.Combine(runtime, "secret.key"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var source = new ClaudeConversationSource(files.Root, runtime, _ => alive);
        // Runtime is nested under metadata in this fixture; its file is not metadata in production.
        var metaRoot = files.FilePath("meta"); Directory.CreateDirectory(metaRoot); File.Move(files.FilePath("local_metadata.json"), Path.Combine(metaRoot, "local_metadata.json"));
        source = new ClaudeConversationSource(metaRoot, runtime, _ => alive);
        var result = source.Read(); Assert.False(result.Unavailable); Assert.Equal(expected, Assert.Single(result.Items).Status);
    }
    [Fact]
    public void ClaudeCachesUnchangedMetadataAndIsolatesMalformedOrLockedJson()
    {
        using var files = new ServiceFiles(); var runtime = files.FilePath("live"); Directory.CreateDirectory(runtime);
        var path = files.Json("local_a.json", new { sessionId = "local_" + Guid.NewGuid(), title = "虚构标题" });
        var source = new ClaudeConversationSource(files.Root, runtime);
        Assert.False(source.Read().Unavailable);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(source.Read().Unavailable); // mtime/size cache: no second open
        File.WriteAllText(path, "{");
        Assert.False(source.Read().Unavailable); Assert.Single(source.Read().Items);
        var another = new ClaudeConversationSource(files.Root, runtime);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Assert.Empty(another.Read().Items);
        Assert.True(new ClaudeConversationSource(files.FilePath("missing"), runtime).Read().Unavailable);
    }
    [Fact]
    public void ClaudeCompletionRequiresClosedTurnAndArchivedRowsAreRemoved()
    {
        using var files = new ServiceFiles();
        files.Json("local_a.json", new { sessionId = "one", title = "虚构", turnOpenAt = Now.AddMinutes(-3), lastTurnEdgeAt = Now.AddMinutes(-1) });
        files.Json("local_b.json", new { sessionId = "two", title = "归档", isArchived = true });
        var result = new ClaudeConversationSource(files.Root, files.FilePath("missing")).Read();
        Assert.Equal(ConversationStatus.Completed, Assert.Single(result.Items).Status);
    }
    [Theory]
    [InlineData("idle", -1, ConversationStatus.Completed)] // the app keeps the process after the turn
    [InlineData("idle", -5, ConversationStatus.Idle)] // the end of an earlier turn says nothing about this one
    [InlineData("busy", -1, ConversationStatus.Running)]
    [InlineData("new_future_status", -1, ConversationStatus.Idle)]
    public void ALiveIdleProcessWithAClosedTurnIsCompleted(string status, int edgeMinutes, ConversationStatus expected)
    {
        using var files = new ServiceFiles(); var runtime = Directory.CreateDirectory(files.FilePath("runtime")).FullName; var meta = Directory.CreateDirectory(files.FilePath("meta")).FullName;
        File.WriteAllText(Path.Combine(meta, "local_a.json"), JsonSerializer.Serialize(new { sessionId = "one", cliSessionId = "cli", title = "虚构", turnOpenAt = Now.AddMinutes(-3), lastTurnEdgeAt = Now.AddMinutes(edgeMinutes) }));
        File.WriteAllText(Path.Combine(runtime, "live.json"), JsonSerializer.Serialize(new { sessionId = "cli", hostSessionId = "one", pid = 123, status, statusUpdatedAt = Now }));
        var item = Assert.Single(new ClaudeConversationSource(meta, runtime, _ => true).Read().Items);
        Assert.Equal(expected, item.Status);
        Assert.Equal(expected == ConversationStatus.Completed ? Now.AddMinutes(-1) : null, item.CompletedAt);
    }
    // The chat list and the work window read the same files with their own code; they must give the same answer.
    [Theory]
    [InlineData("idle", -5, true)] [InlineData("idle", 1, false)] // 1: a newer message whose turn has not opened yet
    [InlineData("new_future_status", -5, false)] [InlineData("", -5, false)] [InlineData("busy", -5, false)]
    public void ChatListAndWorkWindowAgreeOnWhatIsFinished(string status, int messageMinutes, bool finished)
    {
        using var files = new ServiceFiles(); var runtime = Directory.CreateDirectory(files.FilePath("runtime")).FullName; var meta = Directory.CreateDirectory(files.FilePath("meta")).FullName; var missing = files.FilePath("missing");
        File.WriteAllText(Path.Combine(meta, "local_a.json"), JsonSerializer.Serialize(new { sessionId = "one", cliSessionId = "cli", title = "虚构", turnOpenAt = Now.AddMinutes(-5), lastTurnEdgeAt = Now, latestUserFrameAt = Now.AddMinutes(messageMinutes) }));
        File.WriteAllText(Path.Combine(runtime, "live.json"), JsonSerializer.Serialize(new { sessionId = "cli", hostSessionId = "one", pid = 123, status, statusUpdatedAt = Now }));
        Assert.Equal(finished, Assert.Single(new ClaudeConversationSource(meta, runtime, _ => true).Read().Items).Status == ConversationStatus.Completed);
        Assert.Equal(finished, WorkStatus.IsEnded(Assert.Single(new WorkMonitorCollector(new(missing, meta, runtime, missing, missing, missing), _ => true).Read().Tasks).Status));
    }
    [Theory]
    [InlineData("running", ConversationStatus.Running)] [InlineData("waiting_for_input", ConversationStatus.Waiting)]
    [InlineData("error", ConversationStatus.Error)] [InlineData("completed", ConversationStatus.Completed)] [InlineData("unknown", ConversationStatus.Idle)]
    public void NimbalystReadsLocalDatabaseAndUnknownStaysIdle(string status, ConversationStatus expected)
    {
        using var files = new ServiceFiles(); var db = files.Database("nim.sqlite", $"CREATE TABLE ai_sessions(id,title,status,last_activity,is_archived,workspace_id); INSERT INTO ai_sessions VALUES('id','虚构','{status}','{Now:O}',0,'project'); INSERT INTO ai_sessions VALUES('archived','归档','running','{Now:O}',1,'project');");
        var result = new NimbalystConversationSource(db).Read(); Assert.False(result.Unavailable);
        var item = Assert.Single(result.Items); Assert.Equal(expected, item.Status); Assert.Equal("project", item.ProjectId);
    }
    [Fact]
    public void MissingLockedAndChangedSchemaAreIsolated()
    {
        using var files = new ServiceFiles();
        Assert.True(new NimbalystConversationSource(files.FilePath("missing.sqlite")).Read().Unavailable);
        Assert.False(File.Exists(files.FilePath("missing.sqlite")));
        var db = files.Database("nim.sqlite", "CREATE TABLE ai_sessions(id,title,status,last_activity,is_archived);");
        var handle = files.Lock(db);
        try { Assert.True(new NimbalystConversationSource(db).Read().Unavailable); }
        finally { _ = ServiceFiles.Close(handle); }
        var bad = files.Database("bad.sqlite", "CREATE TABLE wrong(id);");
        Assert.True(new NimbalystConversationSource(bad).Read().Unavailable);
        Assert.True(new CodexConversationSource(bad).Read().Unavailable);
    }
    [Fact]
    public void WalOnlyChangesTriggerReloadAndLockedCodexFailsClosed()
    {
        using var files = new ServiceFiles();
        var path = files.Database("wal.sqlite", "CREATE TABLE ai_sessions(id,title,status,last_activity,is_archived);");
        var handle = files.Connection(path);
        try
        {
            ServiceFiles.Execute(handle, "PRAGMA journal_mode=WAL; INSERT INTO ai_sessions VALUES('id','虚构','running','2026-12-13T03:00:00Z',0);");
            var source = new NimbalystConversationSource(path); Assert.Equal(ConversationStatus.Running, Assert.Single(source.Read().Items).Status);
            var main = LocalStamp.File(path); var wal = LocalStamp.File(path + "-wal");
            ServiceFiles.Execute(handle, "UPDATE ai_sessions SET status='waiting_for_input';");
            Assert.Equal(main, LocalStamp.File(path)); Assert.NotEqual(wal, LocalStamp.File(path + "-wal"));
            Assert.Equal(ConversationStatus.Waiting, Assert.Single(source.Read().Items).Status);
        }
        finally { _ = ServiceFiles.Close(handle); }
        var codex = files.Database("locked.sqlite", "CREATE TABLE threads(id,title,source,archived,rollout_path,recency_at_ms);");
        var locked = files.Lock(codex);
        try { Assert.True(new CodexConversationSource(codex).Read().Unavailable); }
        finally { _ = ServiceFiles.Close(locked); }
    }
    [Fact]
    public void CodexFiltersThreadsReadsOnlyTwelveRolloutsAndKeepsSixtyTitles()
    {
        using var files = new ServiceFiles();
        var rollout = files.FilePath("rollout.jsonl");
        File.WriteAllText(rollout, Event("task_started"));
        var sql = "CREATE TABLE threads(id,title,name,source,thread_source,archived,rollout_path,recency_at_ms,project_id);";
        for (var i = 0; i < 65; i++) sql += $"INSERT INTO threads VALUES('{Guid.NewGuid()}','虚构{i}',NULL,'cli',NULL,0,'{(i < 12 ? rollout.Replace("'", "''") : "missing")}',{1000 - i},'project');";
        sql += "INSERT INTO threads VALUES('archived','','','cli',NULL,1,NULL,9999,NULL),('child','','','{\"subagent\":true}',NULL,0,NULL,9999,NULL),('exec','','','exec',NULL,0,NULL,9999,NULL);";
        var db = files.Database("codex.sqlite", sql); var source = new CodexConversationSource(db);
        var rows = source.Read(); Assert.False(rows.Unavailable); Assert.Equal(60, rows.Items.Length);
        Assert.Equal(12, rows.Items.Count(c => c.Status == ConversationStatus.Running)); Assert.DoesNotContain(rows.Items, c => c.Id is "archived" or "child" or "exec");
        File.AppendAllText(rollout, Event("task_complete"));
        Assert.Equal(ConversationStatus.Completed, source.Read().Items[0].Status);
    }
    private static string Event(string type, string turn = "turn") => JsonSerializer.Serialize(new { timestamp = Now.ToString("O"), type = "event_msg", payload = new { type, turn_id = turn } }) + "\n";
    [Fact]
    public void RolloutHandlesPartialLinesForeignTurnsErrorsAbortAndReplacement()
    {
        using var files = new ServiceFiles(); var path = files.FilePath("rollout.jsonl"); var reader = new RolloutStatusReader();
        File.WriteAllText(path, Event("task_started") + Event("task_complete", "other") + "{bad}\n"); Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
        var complete = Event("task_complete"); File.AppendAllText(path, complete[..^1]); Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
        File.AppendAllText(path, "\n"); Assert.Equal(ConversationStatus.Completed, reader.Read(path).Status);
        File.AppendAllText(path, Event("task_started")); Assert.Equal(ConversationStatus.Completed, reader.Read(path).Status); // terminal duplicate
        File.AppendAllText(path, Event("task_started", "new") + Event("stream_error", "new")); Assert.Equal(ConversationStatus.Error, reader.Read(path).Status);
        File.AppendAllText(path, Event("turn_aborted", "new")); Assert.Equal(ConversationStatus.Idle, reader.Read(path).Status);
        File.WriteAllText(path, Event("task_started", "replacement")); Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
    }
    [Fact]
    public void CompletionExpiryOpeningAndPriorityUseTimeAndActualStatus()
    {
        Conversation C(string id, ConversationStatus status, int minutes) => new(TargetApp.Codex, id, "虚构", status, Now.AddMinutes(-minutes), Now.AddMinutes(-minutes));
        var completed = C("opened", ConversationStatus.Completed, 1);
        var result = ConversationRules.Select([C("idle", ConversationStatus.Idle, 0), C("old", ConversationStatus.Completed, 31), completed,
            C("error", ConversationStatus.Error, 4), C("busy", ConversationStatus.Running, 3), C("waiting", ConversationStatus.Waiting, 8), C("fresh", ConversationStatus.Completed, 2)],
            new Dictionary<string, DateTimeOffset> { [completed.Key] = Now }, Now);
        Assert.Equal(new[] { "waiting", "error", "busy", "fresh" }, result.Take(4).Select(c => c.Id));
        Assert.Equal(ConversationStatus.Idle, result.Single(c => c.Id == "opened").Status); Assert.Equal(6, result.Length);
    }
    [Theory]
    [InlineData(nameof(TargetApp.Claude), "local_00000000-0000-0000-0000-000000000000", "claude://code/continue?session=")]
    [InlineData(nameof(TargetApp.Codex), "00000000-0000-0000-0000-000000000000", "codex://threads/")]
    public void ConversationLinksUseValidatedIdsOnly(string appName, string id, string prefix)
    {
        var app = TargetApp.ReadStored(appName);
        var c = new Conversation(app, id, "& injected title", ConversationStatus.Idle, Now);
        Assert.Equal(prefix + id, ConversationRules.Link(c)); Assert.True(OpenLinks.IsAllowed(prefix + id));
        Assert.Null(ConversationRules.Link(c with { Id = id + "&x=y" })); Assert.Null(ConversationRules.Link(c with { Id = "bad" }));
        Assert.Null(ConversationRules.Link(c with { Id = id + "\n" })); Assert.Null(ConversationRules.Link(c with { Id = " " + id }));
    }
    [Fact]
    public async Task PollingStartsOnlyWhenVisibleExpandedStopsAndEmitsOnlyChanges()
    {
        var source = new FakeSource(); await using var service = new ConversationService([source], TimeSpan.FromMilliseconds(20));
        var notices = 0; var events = 0; var callerThread = Environment.CurrentManagedThreadId; var eventThread = callerThread;
        service.Changed += _ => { Interlocked.Increment(ref events); eventThread = Environment.CurrentManagedThreadId; };
        service.Notice += _ => Interlocked.Increment(ref notices);
        service.SetPresentation(false, true); await Task.Delay(60); Assert.Equal(0, source.Calls);
        service.SetPresentation(true, false); await Task.Delay(60); Assert.Equal(0, source.Calls);
        service.SetPresentation(true, true);
        await Task.Delay(120); Assert.True(source.Calls > 0); Assert.Equal(1, events); Assert.Equal(1, notices);
        service.SetPresentation(false, true); await Task.Delay(50); var calls = source.Calls; await Task.Delay(70); Assert.Equal(calls, source.Calls);
        source.Result = new([new(TargetApp.Claude, "fake", "虚构", ConversationStatus.Idle, Now)], false);
        service.SetPresentation(true, true); await Task.Delay(80); service.SetPresentation(true, false);
        Assert.Equal(2, events); Assert.Single(service.Current.Visible); Assert.Empty(service.Current.Unavailable);
        _ = eventThread; // thread identity can be reused by xUnit; no SynchronizationContext is captured.
    }
    private sealed class FakeSource : IConversationSource
    {
        public TargetApp App => TargetApp.Claude; public int Calls;
        internal ConversationResult Result = new([], true);
        public ConversationResult Read() { Interlocked.Increment(ref Calls); return Result; }
    }
}
