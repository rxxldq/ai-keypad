using System.Collections.Immutable;
using System.IO;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Fix3LauncherTests
{
    private static Recommendation Conversation(string id, string title) => new(RecommendationKind.Conversation, TargetApp.Claude, "接着聊「" + title + "」", "刚刚", 1,
        Conversation: new(TargetApp.Claude, id, title, ConversationStatus.Idle, DateTimeOffset.Now));

    // Fix 12: two same-titled recommendations are two rows with two controls; one conversation listed twice is one row.
    [Fact]
    public void SameTitleRecommendationsRenderAsSeparateRowsAndNoStaleRowsAreKept()
    {
        PresentationTests.Sta(() =>
        {
            var view = new LauncherView { Results = [Conversation("a", "同名对话"), Conversation("b", "同名对话"), Conversation("a", "同名对话")] };
            view.Render();
            Assert.Equal(2, view.Results.Length);                    // the repeated id was dropped
            Assert.Equal(2, view.CachedRows);
            view.Results = [Conversation("c", "新的")]; view.Render();
            Assert.Equal(1, view.CachedRows);                        // only the current result stays cached
            view.Results = [Conversation("a", "同名对话"), Conversation("b", "同名对话")]; view.Render();   // no exception on a second render
            Assert.Equal(2, view.CachedRows);
        });
    }

    // Fix 14: the name box and the planned folder agree, and a renamed draft is planned again.
    [Fact]
    public async Task MaximumLengthDuplicatePlanIsAcceptedWithItsSuffixIntact()
    {
        using var f = new ServiceFiles();
        var name = new string('a', 80);
        Directory.CreateDirectory(Path.Combine(f.Root, name));
        for (var i = 2; i < 10; i++) Directory.CreateDirectory(Path.Combine(f.Root, name[..78] + "-" + i));
        var plan = NewProjectPlanner.Plan(name, f.Root, []);
        Assert.True((await NewProjectPlanner.CreateAsync(plan, "fixture", true, DateTimeOffset.Now)).Success);
        Assert.Equal(name[..77] + "-10", plan.Name);
        Assert.Equal(plan, NewProjectPlanner.FromFolder(plan.Folder));
    }

    [Fact]
    public async Task ADuplicateNameIsPlannedWithItsSuffixAndTheConfirmedPlanIsAccepted()
    {
        using var f = new ServiceFiles();
        var root = Directory.CreateDirectory(f.FilePath("projects")).FullName; Directory.CreateDirectory(Path.Combine(root, "记账"));
        var plan = NewProjectPlanner.Plan("记账", root, []);
        Assert.Equal("记账-2", plan.Name);                              // what the name box shows
        var confirmed = NewProjectPlanner.FromFolder(plan.Folder)!;
        Assert.Equal(plan, confirmed);
        Assert.True((await NewProjectPlanner.CreateAsync(confirmed, "想法", true, DateTimeOffset.Now)).Success);
        Assert.True(Directory.Exists(Path.Combine(root, "记账-2")));
        // The name the user first typed would be refused by the creator: the root cause of the old mismatch.
        Assert.False((await NewProjectPlanner.CreateAsync(new("记账", root, Path.Combine(root, "记账-3")), "想法", true, DateTimeOffset.Now)).Success);
        var renamed = NewProjectPlanner.Plan("另一个想法", root, []);                // typing a new name plans again
        Assert.Equal(Path.Combine(root, "另一个想法"), renamed.Folder);
        Assert.Equal("记账-3", NewProjectPlanner.Plan("记账", root, []).Name);
        Assert.Null(NewProjectPlanner.FromFolder(Path.GetPathRoot(Path.GetTempPath())));
        Assert.Null(NewProjectPlanner.FromFolder(""));
    }
}
