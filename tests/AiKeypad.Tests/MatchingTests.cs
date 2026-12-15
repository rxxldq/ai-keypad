using System.Text.Json.Nodes;
using System.IO;

namespace AiKeypad.Tests;

public class MatchingTests
{
    [Theory]
    [InlineData(@"C:\Example\Program Files\WindowsApps\Claude_1_x64\app\Claude.exe", nameof(TargetApp.Claude))]
    [InlineData(@"C:\Example\program files\windowsapps\CLAUDE_1\APP\CLAUDE.EXE", nameof(TargetApp.Claude))]
    [InlineData(@"C:\Example\Program Files\WindowsApps\OpenAI.Codex_1\app\ChatGPT.exe", nameof(TargetApp.Codex))]
    [InlineData(@"C:\Example\Users\a\AppData\Local\Programs\Nimbalyst\Nimbalyst.exe", nameof(TargetApp.Nimbalyst))]
    [InlineData(@"C:\Example\nimbalyst\NIMBALYST.EXE", nameof(TargetApp.Nimbalyst))]
    [InlineData(@"C:\Example\Users\a\claude-code\1\claude.exe", nameof(TargetApp.None))]
    [InlineData(@"C:\Example\Program Files\WindowsApps\Claude_1\claude-code\claude.exe", nameof(TargetApp.None))]
    [InlineData(@"C:\Example\Program Files\WindowsApps\OpenAI.Codex_1\app\codex.exe", nameof(TargetApp.None))]
    [InlineData(@"C:\Example\Tools\ChatGPT.exe", nameof(TargetApp.None))]
    [InlineData(@"C:\Example\Tools\Claude.exe", nameof(TargetApp.None))]
    [InlineData(@"C:\Example\Nimbalyst\Nimbalyst.exe.bak", nameof(TargetApp.None))]
    [InlineData(@"Nimbalyst\Nimbalyst.exe", nameof(TargetApp.None))]
    [InlineData(null, nameof(TargetApp.None))]
    public void RecognizesOnlyDesktopImagePaths(string? path, string appName)
    {
        var expected = TargetApp.ReadStored(appName);
        Assert.Equal(expected, TargetIdentity.FromPath(path));
    }

    [Theory]
    [InlineData(" Send ", "Send")]
    [InlineData("send Enter", "Send")]
    [InlineData("发送 Ctrl+Enter", "发送")]
    [InlineData("Deny Esc", "Deny")]
    [InlineData("Send ⏎", "Send")]
    [InlineData("Send ↵", "Send")]
    public void AcceptsExactLabelWithSingleShortcutSuffix(string actual, string allowed) =>
        Assert.Single(ButtonMatcher.Find([new(actual, true, false, () => { })], [allowed]));

    [Theory]
    [InlineData("Always allow", "Allow")]
    [InlineData("Allow this conversation", "Allow")]
    [InlineData("始终允许", "允许")]
    [InlineData("发送反馈", "发送")]
    [InlineData("Send message", "Send")]
    [InlineData("Send Enter Esc", "Send")]
    public void RejectsSubstringAndExtraText(string actual, string allowed) =>
        Assert.Empty(ButtonMatcher.Find([new(actual, true, false, () => { })], [allowed]));

    [Fact]
    public void DefaultsAndPublishedFileAgreeAndValidateWithoutDrops()
    {
        var published = Labels.Load(Path.Combine(AppContext.BaseDirectory, "labels.json"), out var notice);
        Assert.Null(notice);
        var defaults = Labels.Parse(Labels.Defaults().ToJson(), out var defaultNotice);
        Assert.Null(defaultNotice);
        foreach (var app in new[] { TargetApp.Claude, TargetApp.Codex, TargetApp.Nimbalyst })
            foreach (var action in new[] { KeyAction.Approve, KeyAction.ApproveSession, KeyAction.ApproveAlways, KeyAction.Reject })
                Assert.Equal(defaults.For(app, action), published.For(app, action));
    }

    [Theory]
    [InlineData("Claude", "Allow", "Allow for this session", "Always allow", "Deny", "claude://code/new?q=hello")]
    [InlineData("Codex", "Allow once", "Allow this conversation", "Always allow", "Deny", "codex://new?prompt=hello")]
    [InlineData("Nimbalyst", "Allow Once", "Session", "Always", "Deny", null)]
    public void BuiltInApplicationBehavior(string name, string once, string session, string always, string reject, string? newLink)
    {
        var app = name switch { "Claude" => TargetApp.Claude, "Codex" => TargetApp.Codex, _ => TargetApp.Nimbalyst };
        var labels = Labels.Defaults();
        foreach (var (action, expected) in new[] { (KeyAction.Approve, once), (KeyAction.ApproveSession, session),
            (KeyAction.ApproveAlways, always), (KeyAction.Reject, reject) })
            Assert.Contains(expected, labels.For(app, action));
        Assert.Equal(newLink, OpenLinks.NewConversation(app, "hello"));
    }

    [Theory]
    [InlineData("Allow all sites")]
    [InlineData("Always allow for any website")]
    [InlineData("All Domains")]
    [InlineData("Always ask")]
    [InlineData("Always allow options")]
    public void ForbiddenNamesCannotBeEnabledInAnyApprovalClass(string label)
    {
        foreach (var category in Labels.ApprovalKinds) Assert.False(Labels.IsSafeApproval(category, label));
    }

    [Theory]
    [InlineData(KeyAction.Approve, "Allow once")]
    [InlineData(KeyAction.Approve, "Allow")]
    [InlineData(KeyAction.ApproveSession, "Allow for this task")]
    [InlineData(KeyAction.ApproveSession, "Session")]
    [InlineData(KeyAction.ApproveAlways, "Always")]
    [InlineData(KeyAction.ApproveAlways, "总是允许")]
    public void ApprovalLabelsMatchOnlyTheirOwnClass(KeyAction expected, string label)
    {
        foreach (var category in Labels.ApprovalKinds) Assert.Equal(category == expected, Labels.IsSafeApproval(category, label));
    }

    [Theory]
    [InlineData(KeyAction.Approve, "ALLOW THIS CONVERSATION")]
    [InlineData(KeyAction.Approve, "始终允许")]
    [InlineData(KeyAction.ApproveSession, "Allow this session for ALL tools")]
    [InlineData(KeyAction.ApproveSession, "Allow ANY task")]
    [InlineData(KeyAction.ApproveAlways, "Always allow all apps")]
    [InlineData(KeyAction.ApproveAlways, "总是允许所有工具")]
    public void InvalidConfiguredNamesAreDroppedWithNotice(KeyAction category, string label)
    {
        var json = JsonNode.Parse(Labels.Defaults().ToJson())!;
        json["Claude"]![category.JsonKey()] = new JsonArray(label);
        var loaded = Labels.Parse(json.ToJsonString(), out var notice);
        Assert.NotNull(notice);
        Assert.Empty(loaded.For(TargetApp.Claude, category));
    }

    [Fact]
    public void CrossCategoryDuplicateIsRemovedFromBothIncludingShortcutVariants()
    {
        var json = JsonNode.Parse(Labels.Defaults().ToJson())!;
        json["Claude"]!["approve"] = new JsonArray("Allow once", "Allow for this session Enter");
        json["Claude"]!["approveSession"] = new JsonArray("ALLOW FOR THIS SESSION");
        var loaded = Labels.Parse(json.ToJsonString(), out var notice);
        Assert.NotNull(notice);
        Assert.Equal(new[] { "Allow once" }, loaded.For(TargetApp.Claude, KeyAction.Approve));
        Assert.Empty(loaded.For(TargetApp.Claude, KeyAction.ApproveSession));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void CorruptConfigFallsBack(string json)
    {
        var loaded = Labels.Parse(json, out var notice);
        Assert.NotNull(notice);
        Assert.Contains("Allow once", loaded.For(TargetApp.Codex, KeyAction.Approve));
    }

    [Fact]
    public void MissingConfigFallsBack()
    {
        var loaded = Labels.Load(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".json"), out var notice);
        Assert.NotNull(notice);
        Assert.Contains("Always", loaded.For(TargetApp.Nimbalyst, KeyAction.ApproveAlways));
    }
}
