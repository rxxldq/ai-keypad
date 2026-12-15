using System.IO;
namespace AiKeypad.Tests;

public class OpenActionsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-13T03:00:00Z");
    [Theory]
    [InlineData("& ? #\n\" 中文")]
    [InlineData("/dangerous command &folder=C:\\Example\\other")]
    public void NewConversationLinksEncodeEveryParameterAndOnlyPrefill(string input)
    {
        using var files = new ServiceFiles();
        var project = new ProjectEntry(TargetApp.Claude, "id&?", "设备维护", [], files.Root, Now, true);
        var claude = OpenLinks.NewConversation(TargetApp.Claude, input, project)!;
        var text = input.StartsWith('/') ? " " + input : input;
        Assert.Equal("claude://code/new?q=" + Uri.EscapeDataString(text) + "&folder=" + Uri.EscapeDataString(files.Root), claude);
        Assert.DoesNotContain('\n', claude); Assert.DoesNotContain('"', claude);
        var codex = OpenLinks.NewConversation(TargetApp.Codex, input, project with { App = TargetApp.Codex });
        Assert.Equal("codex://new?prompt=" + Uri.EscapeDataString(input) + "&path=" + Uri.EscapeDataString(files.Root), codex);
        Assert.Null(OpenLinks.NewConversation(TargetApp.Claude, new string('中', 4001)));
    }
    [Fact]
    public void CodexMissingAndManagedRootUseOnlyProjectId()
    {
        using var files = new ServiceFiles(); var root = files.FilePath(@".codex\.chatgpt-projects\one"); Directory.CreateDirectory(root);
        var p = new ProjectEntry(TargetApp.Codex, "id&?", "虚构", [], root, Now, true);
        Assert.Equal("codex://new?prompt=hello&projectId=id%26%3F", OpenLinks.NewConversation(TargetApp.Codex, "hello", p));
        Assert.Equal("codex://new?prompt=hello&projectId=id%26%3F", OpenLinks.NewConversation(TargetApp.Codex, "hello", p with { Path = files.FilePath("missing") }));
        Assert.False(OpenLinks.IsAllowed("https://example.com")); Assert.False(OpenLinks.IsAllowed("cmd://anything")); Assert.False(OpenLinks.IsAllowed("codex://threads/not-a-guid"));
    }
    [Fact]
    public async Task OpeningConversationMarksCompletedReadOnlyAfterSuccessfulOpenAndNeverSends()
    {
        var c = new Conversation(TargetApp.Codex, Guid.NewGuid().ToString(), "private fictional title", ConversationStatus.Completed, Now, Now.AddMinutes(-1));
        await using var conversations = new ConversationService([new Source(c)], clock: () => Now);
        var desktop = new FakeDesktop(); var actions = new OpenActionService(desktop, conversations);
        await conversations.ReadOnceAsync(); Assert.Equal(ConversationStatus.Completed, conversations.Current.Visible[0].Status);
        Assert.True((await actions.OpenConversationAsync(c)).Success); await conversations.ReadOnceAsync(); Assert.Equal(ConversationStatus.Idle, conversations.Current.Visible[0].Status);
        Assert.Equal(ConversationStatus.Idle, conversations.Current.Recent[0].Status);
        Assert.Single(desktop.Links); Assert.DoesNotContain(c.Title, desktop.Links[0]); Assert.Empty(desktop.Copies);
        Assert.False((await actions.OpenConversationAsync(c with { Id = "injection?" })).Success); Assert.Single(desktop.Links);
    }
    [Fact]
    public async Task NimbalystContinuationOnlyFocusesAndProjectOpenCopiesBeforeOpeningManager()
    {
        var desktop = new FakeDesktop(); var actions = new OpenActionService(desktop);
        var result = await actions.OpenConversationAsync(new(TargetApp.Nimbalyst, "any", "虚构", ConversationStatus.Idle, Now));
        Assert.Equal("已切到 Nimbalyst，请在列表里选", result.Status); Assert.Empty(desktop.Links); Assert.Empty(desktop.Copies);
        var project = new ProjectEntry(TargetApp.Nimbalyst, "id", "个人网站", [], null, Now, false);
        result = await actions.OpenProjectAsync(TargetApp.Nimbalyst, "输入&内容", project); Assert.True(result.Success);
        Assert.Equal(new[] { "focus", "copy", "focus", "link" }, desktop.Calls); Assert.Equal("输入&内容", desktop.Copies[0]); Assert.Equal(OpenLinks.NimbalystProjects, Assert.Single(desktop.Links));
    }
    [Theory]
    [InlineData("../a:b?*", "..ab")]
    [InlineData("CON", "_CON")] [InlineData("nul.txt", "_nul.txt")] [InlineData("LPT1", "_LPT1")]
    [InlineData("...", "新项目")] [InlineData("valid. ", "valid")]
    public void NamesRejectTraversalIllegalCharactersAndReservedNames(string input, string expected) => Assert.Equal(expected, NewProjectPlanner.CleanName(input));
    [Fact]
    public async Task PlanningAndUnconfirmedOpenNeverWriteAndConfirmedCreationIsLimitedToOwnFolder()
    {
        using var files = new ServiceFiles(); var plan = NewProjectPlanner.Plan("新项目", files.Root, []); Assert.False(Directory.Exists(plan.Folder));
        var desktop = new FakeDesktop(); var actions = new OpenActionService(desktop);
        Assert.False((await actions.CreateAndOpenProjectAsync(plan, "用户那句话", false, Now)).Success); Assert.False(Directory.Exists(plan.Folder)); Assert.Empty(desktop.Calls);
        Assert.True((await actions.CreateAndOpenProjectAsync(plan, "用户那句话", true, Now)).Success);
        Assert.Equal("用户那句话\n\n2026-12-13\n", await File.ReadAllTextAsync(Path.Combine(plan.Folder, "项目说明.md")));
        Assert.Equal(plan.Folder, Assert.Single(desktop.Copies)); Assert.Equal(OpenLinks.NimbalystProjects, Assert.Single(desktop.Links));
        Assert.False((await actions.CreateAndOpenProjectAsync(plan, "another sentence", true, Now)).Success);
        Assert.DoesNotContain("another sentence", File.ReadAllText(Path.Combine(plan.Folder, "项目说明.md"))); Assert.Single(desktop.Links);
        Assert.EndsWith("-2", NewProjectPlanner.Plan("新项目", files.Root, []).Name);
    }
    [Fact]
    public async Task NonemptyFolderIsUntouchedAndFolderEscapeIsRejected()
    {
        using var files = new ServiceFiles(); var folder = files.FilePath("existing"); Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, "original.txt"), "keep");
        var result = await NewProjectPlanner.CreateAsync(new("existing", files.Root, folder), "text", true, Now);
        Assert.False(result.Success); Assert.Equal("keep", File.ReadAllText(Path.Combine(folder, "original.txt"))); Assert.Single(Directory.GetFiles(folder));
        result = await NewProjectPlanner.CreateAsync(new("escape", files.Root, Path.Combine(files.Root, "..", "escape")), "text", true, Now); Assert.False(result.Success);
    }
    [Fact]
    public void MissingDefaultRootFallsBackToMostUsedExistingNimbalystParent()
    {
        using var files = new ServiceFiles(); var parent = files.FilePath("parent"); Directory.CreateDirectory(Path.Combine(parent, "one")); Directory.CreateDirectory(Path.Combine(parent, "two"));
        var projects = new[] { new ProjectEntry(TargetApp.Nimbalyst, "1", "one", [], Path.Combine(parent, "one"), Now, true), new ProjectEntry(TargetApp.Nimbalyst, "2", "two", [], Path.Combine(parent, "two"), Now, true) };
        Assert.Equal(parent, NewProjectPlanner.Plan("new", files.FilePath("missing"), projects).Root);
    }
    private sealed class Source(Conversation conversation) : IConversationSource
    { public TargetApp App => conversation.App; public ConversationResult Read() => new([conversation], false); }
    private sealed class FakeDesktop : IDesktopActions
    {
        internal readonly List<string> Calls = [], Links = [], Copies = [];
        public Task OpenLinkAsync(string link) { Assert.True(OpenLinks.IsAllowed(link)); Calls.Add("link"); Links.Add(link); return Task.CompletedTask; }
        public Task CopyTextAsync(string text) { Calls.Add("copy"); Copies.Add(text); return Task.CompletedTask; }
        public Task<bool> FocusExistingAsync(TargetApp app) { Assert.Equal(TargetApp.Nimbalyst, app); Calls.Add("focus"); return Task.FromResult(true); }
    }
}
