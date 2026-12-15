using System.IO;
using System.Text.Json;

namespace AiKeypad.Tests;

public sealed class SourceIsolationTests
{
    [Fact]
    public void ClaudeSkipsUnrelatedAndBadFilesAndRetriesLockedFileWithoutAStampChange()
    {
        using var f = new ServiceFiles();
        f.Json("scheduled-tasks.json", new { scheduledTasks = Array.Empty<object>() });
        f.Json("local_first.json", new { sessionId = "first" });
        var retry = f.Json("local_retry.json", new { sessionId = "retry" });
        File.WriteAllText(f.FilePath("local_duplicate.json"), "{\"sessionId\":\"old\",\"sessionId\":\"duplicate\"}");
        f.Json("local_missing_id.json", new { cwd = f.Root });
        File.WriteAllText(f.FilePath("local_oversized.json"), new string('x', 2 * 1024 * 1024 + 1));
        var source = new ClaudeConversationSource(f.Root, f.FilePath("runtime"));
        var stamp = LocalStamp.File(retry);
        using (var locked = new FileStream(retry, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var partial = source.Read();
            Assert.False(partial.Unavailable);
            Assert.Equal(new[] { "duplicate", "first" }, partial.Items.Select(c => c.Id).Order());
        }
        Assert.Equal(stamp, LocalStamp.File(retry));
        Assert.Equal(3, source.Read().Items.Length);
        File.WriteAllText(retry, "{");
        Assert.Contains(source.Read().Items, c => c.Id == "retry");
        f.Json("local_retry.json", new { sessionId = "retry", isArchived = true });
        Assert.DoesNotContain(source.Read().Items, c => c.Id == "retry");
    }

    [Fact]
    public void CodexKeepsOtherThreadsWhenARolloutIsLockedOrALineIsNotAnObject()
    {
        using var f = new ServiceFiles();
        var path = f.FilePath("rollout.jsonl");
        var eventLine = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\",\"turn_id\":\"a\"}}\n";
        File.WriteAllText(path, "[\"error\"]\n" + eventLine);
        var db = f.Database("codex.sqlite", "CREATE TABLE threads(id,title,source,archived,rollout_path,recency_at_ms);" +
            $"INSERT INTO threads VALUES ('one','one','cli',0,'{path.Replace("'", "''")}',2),('two','two','cli',0,NULL,1),(NULL,'bad','cli',0,NULL,3);");
        var source = new CodexConversationSource(db);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Contains(source.Read().Items, c => c.Id == "two");
        Assert.Equal(ConversationStatus.Running, source.Read().Items.Single(c => c.Id == "one").Status);
        Assert.Equal(2, source.Read().Items.Length);
    }

    [Fact]
    public void NimbalystSkipsRowsWithoutAStableId()
    {
        using var f = new ServiceFiles();
        var db = f.Database("nim.sqlite", "CREATE TABLE ai_sessions(id,title,status,last_activity,is_archived);" +
            "INSERT INTO ai_sessions VALUES (NULL,'bad','running',0,0),('good','good','idle',1,0);");
        var read = new NimbalystConversationSource(db).Read();
        Assert.False(read.Unavailable);
        Assert.Equal("good", Assert.Single(read.Items).Id);
    }

    [Fact]
    public void ClaudeProjectsKeepsLastValidFileAndIgnoresUnrelatedJson()
    {
        using var f = new ServiceFiles();
        var project = Directory.CreateDirectory(f.FilePath("project")).FullName;
        var unrelated = Directory.CreateDirectory(f.FilePath("unrelated")).FullName;
        var file = f.Json("local_good.json", new { sessionId = "good", cwd = project });
        f.Json("scheduled-tasks.json", new { cwd = unrelated });
        var projects = new ClaudeProjects(f.Root);
        Assert.Equal(project, Assert.Single(projects.Read()).Path);
        File.WriteAllText(file, "{");
        Assert.Equal(project, Assert.Single(projects.Read()).Path);
    }

    [Fact]
    public async Task CatalogKeepsGoodProjectsInBothSources()
    {
        using var f = new ServiceFiles();
        var db = f.Database("codex.sqlite", "CREATE TABLE projects(id,name); CREATE TABLE project_roots(project_id,path);" +
            "INSERT INTO projects VALUES (NULL,'bad'),('good','good');");
        var nim = f.Database("nim.sqlite", "CREATE TABLE ai_sessions(workspace_id,last_activity);");
        var settings = f.Json("nim.json", new { recent = new { workspaces = new object[] { 17, f.Root } } });
        var store = new ProjectsStore(f.Json("projects.json", new { projects = Array.Empty<object>() }));
        var catalog = new ProjectCatalog(db, nim, settings, store, f.Root);
        var snapshot = await catalog.RefreshAsync();
        Assert.Empty(snapshot.Unavailable);
        Assert.Contains(snapshot.Projects, p => p.Id == "good");
        Assert.Contains(snapshot.Projects, p => p.App == TargetApp.Nimbalyst && p.Path == f.Root);
    }

    [Fact]
    public void ProjectsStoreSkipsMalformedProjectsAndPreferencesIncludingDuringWrites()
    {
        using var f = new ServiceFiles();
        var path = f.FilePath("projects.json");
        File.WriteAllText(path, """
            {"projects":[{"app":17,"name":"bad"},{"app":"Claude","name":"good","keywords":[7,"valid"]}],
             "preferences":[{"keyword":9},{"keyword":"valid","projectKey":"Claude:good","count":1}]}
            """);
        var store = new ProjectsStore(path);
        var read = store.Read();
        var project = Assert.Single(read.Projects);
        Assert.Equal("valid", Assert.Single(project.Keywords));
        Assert.Equal(1, Assert.Single(read.Preferences).Count);
        store.RecordChoice("valid", project);
        Assert.Equal(2, Assert.Single(store.Read().Preferences).Count);
    }

    [Fact]
    public void WorkCollectorSkipsBadDatabaseRowsAndKeepsLastGoodMetadata()
    {
        using var f = new ServiceFiles();
        var db = f.Database("nim.sqlite", "CREATE TABLE ai_sessions(id,last_activity); INSERT INTO ai_sessions VALUES (NULL,0),('good',1);");
        var meta = f.Json("local_good.json", new { sessionId = "good" });
        f.Json("scheduled-tasks.json", new { sessionId = "unrelated" });
        var missing = f.FilePath("missing");
        var collector = new WorkMonitorCollector(new(missing, f.Root, missing, missing, db, missing));
        File.WriteAllText(f.FilePath("local_bad.json"), "{");
        Assert.Equal(new[] { "Claude:good", "Nimbalyst:good" }, collector.Read().Tasks.Select(t => t.Key).Order());
        File.WriteAllText(meta, "{");
        Assert.Equal(2, collector.Read().Tasks.Count);
    }

    [Fact]
    public void QuotaMalformedDuplicateDoesNotHideEitherValidAccount()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(100);
        using var doc = JsonDocument.Parse("""
            {"claude":{"five_hour":10,"resets":{"five_hour":200}},"claude":false,
             "codex":{"five_hour":20,"resets":{"five_hour":200}}}
            """);
        var snapshot = QuotaService.Parse(doc.RootElement, now);
        Assert.Equal(new double?[] { 90, 80 }, snapshot.Accounts.Select(a => a.FiveHourRemaining));
    }

    [Fact]
    public async Task UnexpectedSourceExceptionDoesNotStopPollingOrBlockOtherSources()
    {
        var transient = new PollSource(TargetApp.Claude, failOnce: true);
        var other = new PollSource(TargetApp.Codex, failOnce: false);
        await using var service = new ConversationService([transient, other], TimeSpan.FromMilliseconds(10));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawOtherWhileClaudeFailed = false;
        service.Changed += snapshot =>
        {
            if (snapshot.Unavailable.Contains(TargetApp.Claude))
                sawOtherWhileClaudeFailed = snapshot.Visible.Any(c => c.App == TargetApp.Codex);
            if (snapshot.Visible.Length == 2) reached.TrySetResult();
        };
        service.SetPresentation(true, true);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(sawOtherWhileClaudeFailed);
    }

    private sealed class PollSource(TargetApp app, bool failOnce) : IConversationSource
    {
        public TargetApp App => app;
        private int _calls;
        public ConversationResult Read() => ++_calls == 1 && failOnce ? throw new NotSupportedException()
            : new([new(app, "stable", "fixture", ConversationStatus.Idle, DateTimeOffset.UnixEpoch)], false);
    }
}
