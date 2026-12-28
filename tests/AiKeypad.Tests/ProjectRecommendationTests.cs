using System.IO;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace AiKeypad.Tests;

public class ProjectRecommendationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T03:00:00Z");
    private static ProjectEntry Project(TargetApp app, string name, params string[] keywords) => new(app, name, name, keywords.ToImmutableArray(), null, Now, false);
    private static RecommendationRequest Request(string input, ImmutableArray<ProjectEntry> projects, ImmutableArray<Conversation> conversations = default, ImmutableArray<KeywordPreference> preferences = default) =>
        new(input, new(projects, preferences.IsDefault ? [] : preferences, []), new([], conversations.IsDefault ? [] : conversations, []), new([], null), Now);
    [Theory]
    [InlineData("电脑风扇太吵想调整一下", nameof(TargetApp.Claude), "设备维护")]
    [InlineData("改一下简历", nameof(TargetApp.Claude), "职业规划")]
    [InlineData("个人网站换首页", nameof(TargetApp.Nimbalyst), "个人网站")]
    public void RequiredExamplesChooseExistingProjects(string input, string appName, string name)
    {
        var app = TargetApp.ReadStored(appName);
        var request = Request(input, [Project(TargetApp.Claude, "设备维护", "风扇", "电脑"), Project(TargetApp.Claude, "职业规划", "简历", "面试"), Project(TargetApp.Nimbalyst, "个人网站")]);
        var first = Recommender.Recommend(request)[0]; Assert.Equal(RecommendationKind.Project, first.Kind); Assert.Equal(app, first.App); Assert.Equal(name, first.Project!.Name); Assert.NotEmpty(first.Reason);
    }
    [Fact]
    public void LongProjectSuggestsNimbalystAndPlanningDoesNotCreateAnyFiles()
    {
        var first = Recommender.Recommend(Request("我想做一个记账 app 大项目", []))[0];
        Assert.Equal(RecommendationKind.NewProject, first.Kind); Assert.Equal(TargetApp.Nimbalyst, first.App);
        using var files = new ServiceFiles();
        var plan = NewProjectPlanner.Plan(first.SuggestedName!, files.Root, []);
        Assert.StartsWith(Path.TrimEndingDirectorySeparator(files.Root) + Path.DirectorySeparatorChar, plan.Folder); Assert.DoesNotContain("大项目", plan.Name);
    }
    [Fact]
    public void NoMatchDoesNotInventProjectAndUsesMoreAvailableQuota()
    {
        var request = Request("今天午饭吃什么", [Project(TargetApp.Claude, "职业规划", "简历")]) with
        { Quotas = new([new(TargetApp.Claude, 10, null, null, null, Now, false, 0), new(TargetApp.Codex, 80, null, null, null, Now, false, 0)], null) };
        var item = Assert.Single(Recommender.Recommend(request)); Assert.Equal(RecommendationKind.DirectConversation, item.Kind); Assert.Equal(TargetApp.Codex, item.App); Assert.Equal("没有明显对应的项目", item.Reason);
    }
    [Fact]
    public void NormalizationFullWidthEnglishBigramsAndConversationThresholdWork()
    {
        Assert.Equal("abc中文", RecommendationText.Normalize("ＡＢＣ，中文！")); Assert.Contains("风扇", RecommendationText.Tokens("风扇太吵")); Assert.Contains("linkedin", RecommendationText.Tokens("ＬｉｎｋｅｄＩｎ 简历"));
        var c = new Conversation(TargetApp.Codex, Guid.NewGuid().ToString(), "风扇太吵", ConversationStatus.Idle, Now);
        var recommendations = Recommender.Recommend(Request("风扇太吵", [], [c])); Assert.Equal(RecommendationKind.Conversation, Assert.Single(recommendations).Kind);
    }
    [Fact]
    public void EmptyInputPrioritizesWaitingThenRecentAndKeepsFour()
    {
        var waiting = new Conversation(TargetApp.Claude, "id", "虚构等待", ConversationStatus.Waiting, Now.AddDays(-3));
        var result = Recommender.Recommend(Request("", [Project(TargetApp.Claude, "最近项目"), Project(TargetApp.Codex, "另一个")], [waiting]));
        Assert.Equal(RecommendationKind.Conversation, result[0].Kind); Assert.Equal("等你处理", result[0].Reason); Assert.Equal(3, result.Length);
    }
    [Fact]
    public void PreferenceStorageContainsKeywordCountsButNeverTheInputSentence()
    {
        using var files = new ServiceFiles();
        var store = new ProjectsStore(files.Json("projects.json", new { projects = new[]
        {
            new { app = "Claude", name = "设备维护", keywords = new[] { "电脑", "风扇" } },
            new { app = "Claude", name = "读书计划", keywords = new[] { "阅读" } }
        } }));
        var initial = store.Read(); Assert.Equal(2, initial.Projects.Length);
        const string sentence = "这台电脑的风扇今天特别吵，帮我检查一下"; var project = initial.Projects[0]; store.RecordChoice(sentence, project);
        var data = File.ReadAllText(files.FilePath("projects.json")); Assert.DoesNotContain(sentence, data); Assert.Contains("preferences", data);
        var after = store.Read(); Assert.All(after.Preferences, p => Assert.Equal(1, p.Count));
        var path = files.FilePath("projects.json");
        var projectsWrite = File.GetLastWriteTimeUtc(path);
        store.RecordChoice(sentence, project);
        File.SetLastWriteTimeUtc(path, projectsWrite.AddSeconds(2));
        Assert.All(store.Read().Preferences, p => Assert.Equal(2, p.Count));
        var beforeScore = Recommender.Recommend(Request(sentence, initial.Projects))[0].Score;
        var afterScore = Recommender.Recommend(Request(sentence, after.Projects, preferences: after.Preferences))[0].Score; Assert.True(afterScore > beforeScore);
    }
    [Fact]
    public async Task CatalogMergesNamesNormalizesRootsKeepsProjectIdAndIsolatesUnavailableSources()
    {
        using var files = new ServiceFiles(); var codexRoot = files.FilePath("codexRoot"); Directory.CreateDirectory(codexRoot);
        var managed = files.FilePath(@"user\.codex\.chatgpt-projects\managed"); Directory.CreateDirectory(managed);
        string Q(string value) => value.Replace("'", "''");
        var codex = files.Database("codex.sqlite", "CREATE TABLE projects(id,name,last_used_at_ms); CREATE TABLE project_roots(project_id,path);" +
            $"INSERT INTO projects VALUES('old','同名',10),('new','同名',20),('managed','归档',30),('missing','不存在',40); INSERT INTO project_roots VALUES('new','{Q(codexRoot)}'),('managed','{Q(managed)}'),('missing','C:\\Example\\no-such-folder');");
        var nimRoot = files.FilePath("personal"); Directory.CreateDirectory(nimRoot);
        var nim = files.Database("nim.sqlite", $"CREATE TABLE ai_sessions(workspace_id,last_activity); INSERT INTO ai_sessions VALUES('site','{Now:O}');");
        var settings = files.Json("app-settings.json", new { recent = new { workspaces = new[] { new { id = "site", name = "个人网站", path = nimRoot }, new { id = "duplicate", name = "重复", path = nimRoot + "\\." }, new { id = "untitled", name = "Untitled Workspace", path = files.FilePath("missing") } } } });
        var catalog = new ProjectCatalog(codex, nim, settings, new ProjectsStore(files.FilePath("projects.json")), files.FilePath("claude-fixture")); var count = 0; catalog.Changed += _ => count++;
        var result = await catalog.RefreshAsync(); Assert.Empty(result.Unavailable); Assert.Equal("new", Assert.Single(result.Projects.Where(p => p.Name == "同名")).Id);
        Assert.Null(result.Projects.Single(p => p.Id == "managed").Path); Assert.Null(result.Projects.Single(p => p.Id == "missing").Path);
        Assert.Single(result.Projects.Where(p => p.App == TargetApp.Nimbalyst && p.Path == nimRoot)); Assert.True(result.Projects[^1].IsUntitled);
        await catalog.RefreshAsync(); Assert.Equal(1, count);
        File.WriteAllText(settings, "{bad"); result = await catalog.RefreshAsync(); Assert.Contains(TargetApp.Nimbalyst, result.Unavailable); Assert.Contains(result.Projects, p => p.App == TargetApp.Codex);
    }
    [Fact]
    public void RecommenderTimeIsMeasuredWithoutFileOrNetworkAccess()
    {
        var projects = Enumerable.Range(0, 100).Select(i => Project(TargetApp.Codex, "测试项目" + i, "测试")).ToImmutableArray();
        var conversations = Enumerable.Range(0, 180).Select(i => new Conversation(TargetApp.Codex, i.ToString(), "虚构标题" + i, ConversationStatus.Idle, Now)).ToImmutableArray();
        var request = Request("测试项目45", projects, conversations); Recommender.Recommend(request);
        var values = new List<double>(); for (var i = 0; i < 30; i++) { var watch = Stopwatch.StartNew(); Recommender.Recommend(request); values.Add(watch.Elapsed.TotalMilliseconds); }
        // Printed evidence includes the maximum; timing variability is reported, not hidden by a flaky assertion.
        Assert.NotEmpty(Recommender.Recommend(request)); Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "timings"));
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "timings", "recommendation.json"), JsonSerializer.Serialize(new { Samples = values.Count, MaxMs = values.Max(), P95Ms = values.Order().ElementAt(28) }));
    }
}
