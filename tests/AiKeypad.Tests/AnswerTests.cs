using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Xunit;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class AnswerTests
{
    [Theory]
    [InlineData("request_user_input")]
    [InlineData("request_user_input_async")]
    public void CodexInputRequestSurfacesAsWaiting(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".jsonl");
        try
        {
            File.WriteAllText(path, """
                {"type":"event_msg","payload":{"type":"task_started","turn_id":"turn"}}
                {"type":"response_item","payload":{"type":"function_call","name":"TOOL","call_id":"ask","arguments":"{\"questions\":[{\"question\":\"Which?\",\"options\":[{\"label\":\"One\"}]}]}"}}
                """.Replace("TOOL", name) + "\n");
            var reader = new RolloutStatusReader();
            Assert.Equal(ConversationStatus.Waiting, reader.Read(path).Status);
            File.AppendAllText(path, """
                {"type":"response_item","payload":{"type":"function_call_output","call_id":"ask","output":"{}"}}
                """ + "\n");
            Assert.Equal(ConversationStatus.Running, reader.Read(path).Status);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("AskUserQuestion", "Claude")]
    [InlineData("mcp__nimbalyst__AskUserQuestion", "Nimbalyst")]
    public void ClaudeShapeCountsQuestionsAndClosesOnMatchingResult(string name, string provider)
    {
        var app = provider == "Claude" ? TargetApp.Claude : TargetApp.Nimbalyst;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".jsonl");
        try
        {
            var call = """
                {"type":"assistant","message":{"content":[{"type":"tool_use","id":"ask","name":"TOOL","input":{"questions":[{"question":"Group?","multiSelect":true,"options":[{"label":"A\u0000B"}]},{"question":"More?"}]}}]}}
                """.Replace("TOOL", name);
            File.WriteAllText(path, call);
            var reader = new RolloutStatusReader();
            reader.Read(path, app);
            Assert.Null(reader.Pending(path, ConversationStatus.Waiting));
            File.AppendAllText(path, "\n");
            reader.Read(path, app);
            var ask = Assert.IsType<PendingAsk>(reader.Pending(path, ConversationStatus.Waiting));
            Assert.Equal(2, ask.QuestionCount);
            File.AppendAllText(path, """
                {"type":"user","message":{"content":[{"type":"text","text":"Fixture"},{"type":"tool_result","tool_use_id":"different"}]}}
                """ + "\n");
            reader.Read(path, app);
            Assert.Equal("ask", reader.Pending(path, ConversationStatus.Waiting)?.CallId);
            File.AppendAllText(path, """
                {"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"ask"},{"type":"text","text":"Fixture"}]}}
                """ + "\n");
            reader.Read(path, app);
            Assert.Null(reader.Pending(path, ConversationStatus.Waiting));
        }
        finally { File.Delete(path); }
    }


    [Fact]
    public void NimbalystSourceResolvesOnlyUniqueLocalClaudeCodeTranscript()
    {
        using var files = new ServiceFiles();
        var id = Guid.NewGuid().ToString("D");
        var database = files.Database("nim.sqlite",
            "CREATE TABLE ai_sessions (id,title,status,last_activity,is_archived,provider,provider_session_id);" +
            $"INSERT INTO ai_sessions VALUES ('chat','Sample','waiting_for_input','0',0,'claude-code','{id}');");
        var projects = Directory.CreateDirectory(files.FilePath("projects"));
        var folder = projects.CreateSubdirectory("first");
        var trace = Path.Combine(folder.FullName, id + ".jsonl");
        File.WriteAllText(trace, """
            {"type":"assistant","message":{"content":[{"type":"tool_use","id":"ask","name":"mcp__nimbalyst__AskUserQuestion","input":{"questions":[{"question":"Go?","options":[{"label":"Yes"}]}]}}]}}
            """ + "\n");
        var source = new NimbalystConversationSource(database, projects.FullName);
        var choice = Assert.Single(source.Read().Items).Ask;
        Assert.Equal(AskKind.Choice, choice?.Kind);
        var duplicate = projects.CreateSubdirectory("second");
        File.Copy(trace, Path.Combine(duplicate.FullName, id + ".jsonl"));
        Assert.Equal(AskKind.Approval, Assert.Single(source.Read().Items).Ask?.Kind);
    }

    [Theory]
    [InlineData("Done. Want another?\n\nSee the summary.", "Want another?")]
    [InlineData("需要其他格式吗？", "需要其他格式吗？")]
    [InlineData("Here:\n> A quotation?", null)]
    [InlineData("> Quote\ncontinued?", null)]
    [InlineData("~~~txt\ninside?\n~~~", null)]
    [InlineData("    command?", null)]
    [InlineData("Old question?\none\ntwo\nthree", null)]
    public void OpenQuestionUsesLastThreeNonemptyLinesOutsideCodeAndQuotes(string text, string? expected)
        => Assert.Equal(expected is not null, AskFold.EndsWithQuestion(text));

    [Fact]
    public void OpenDisappearsAfterUserMessage()
    {
        var fold = new AskFold();
        using var assistant = JsonDocument.Parse("""{"type":"assistant","message":{"content":[{"type":"text","text":"Continue?"}]}}""");
        using var user = JsonDocument.Parse("""{"type":"user","message":{"content":"Yes"}}""");
        fold.Consume(assistant.RootElement, TargetApp.Claude, 1);
        Assert.Null(fold.Pending(ConversationStatus.Running));
        Assert.Equal(AskKind.Open, fold.Pending(ConversationStatus.Completed)?.Kind);
        fold.Consume(user.RootElement, TargetApp.Claude, 2);
        Assert.Null(fold.Pending(ConversationStatus.Completed));
    }

    [Fact]
    public void DiagnosticCountsExcludeUnknownButtonNames()
    {
        var report = App.AppendProbeCounts(new System.Text.StringBuilder(), [new("Fictional choice", true, false, () => { })]);
        Assert.DoesNotContain("Fictional choice", report);
        Assert.Contains("buttons=1 enabled=1 offscreen=0", report);
    }

    private static Conversation Claude => new(TargetApp.Claude, "local_12345678-1234-1234-1234-123456789abc",
        "Fixture", ConversationStatus.Completed, DateTimeOffset.UtcNow);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InlineApprovalHasExactlyFourScopedActions(bool enabled)
    {
        PresentationTests.Sta(() =>
        {
            var actions = new List<KeyAction>();
            var approval = ApprovalView.Create(enabled, () => { }, actions.Add);
            var buttons = Logical(approval).OfType<Button>().Where(b => b.Tag is KeyAction).ToArray();
            Assert.Equal(new[] { KeyAction.Approve, KeyAction.ApproveSession, KeyAction.ApproveAlways, KeyAction.Reject },
                buttons.Select(b => (KeyAction)b.Tag));
            Assert.All(buttons, button => Assert.Equal(enabled, button.IsEnabled));
            if (enabled) Click(buttons[0]);
            Assert.Equal(enabled ? [KeyAction.Approve] : Array.Empty<KeyAction>(), actions);
            Assert.Empty(Logical(approval).OfType<TextBox>());
        });
    }

    [Fact]
    public void RenderApprovalAndNavigationStatesAndCheckScreenTextContrast()
    {
        PresentationTests.Sta(() =>
        {
            var old = Loc.Choice;
            Motion.Override = false;
            try
            {
                foreach (var english in new[] { false, true })
                foreach (var palette in Theme.Palettes)
                {
                    Loc.Choose(english ? UiLanguage.English : UiLanguage.Chinese);
                    Theme.Apply(palette.Id);
                    var prefix = $"{(english ? "en" : "zh")}-{palette.Id}-";
                    var guide = new GuideView(new FakeGuideHost { Detected = GuideFixture.Facts(login: false),
                        Current = new PanelSettings(Theme: palette.Id) });
                    foreach (var page in new[] { GuidePage.About, GuidePage.Settings, GuidePage.DivisionIntro, GuidePage.Division })
                    {
                        guide.Show(page);
                        Stage6dTests.NoCutOff(guide, prefix + page);
                    }
                    guide.Show(GuidePage.HowTo);
                    PresentationTests.Save(prefix + "tutorial-page-3", guide, "answer2");
                    if (palette.Id == "graphite")
                    {
                        guide.Show(GuidePage.Apps);
                        PresentationTests.Save(prefix + "tutorial-page-1", guide, "answer2");
                    }

                    foreach (var name in new[] { "question", "question-and-approval", "approval-expanded", "approval-disabled", "nim-approval", "collapsed-plus-two", "records" })
                    {
                        var view = english ? FixtureEn.Panel() : Fixture.Panel();
                        var approval = view.Conversations.First(chat => chat.Status == ConversationStatus.Waiting);
                        var nim = approval with { App = TargetApp.Nimbalyst };
                        var question = approval with { Id = "fixture-question", Title = english ? "Check layout" : "核对排版",
                            RecordedAsk = new("fixture", AskKind.Choice, 2) };
                        view.Groups = name == "records" ? view.Groups : [];
                        if (name != "records")
                            view.Conversations = name switch
                            {
                                "question" => [question],
                                "question-and-approval" or "approval-expanded" or "approval-disabled" => [question, approval],
                                "nim-approval" => [nim],
                                _ => [question, approval, nim]
                            };
                        view.Target = new(1, approval.App);
                        view.ForegroundHandle = () => 1;
                        view.VerifyApproval = (_, _, _) => Task.FromResult(name == "approval-expanded");
                        view.State.Collapsed = name == "collapsed-plus-two";
                        if (name == "records") view.State.Toggle(view.Conversations.First(chat => chat.Status == ConversationStatus.Running).Key);
                        view.Render();
                        if (name is "approval-expanded" or "approval-disabled") Expand(view, approval);
                        var root = PresentationTests.RenderRoot(view, view.Width + 22);
                        PresentationTests.Layout(root);
                        var screen = Assert.IsType<SoftSurface>(view.Children[1]);
                        foreach (var label in PresentationTests.Tree(screen).OfType<TextBlock>().Where(t => t.IsEnabled &&
                            t.Visibility == Visibility.Visible && t.Text.Length > 0))
                            CheckContrast(label, prefix + name);
                        ((Border)root).Child = null;
                        if (name is not ("records" or "approval-disabled")) PresentationTests.Save(prefix + name, view, "answer2");
                    }
                }
            }
            finally { Motion.Override = null; Loc.Choose(old); Theme.Apply("green"); }
        });
    }

    [Theory]
    [InlineData("user")]
    [InlineData("task_complete")]
    [InlineData("turn_aborted")]
    [InlineData("session_end")]
    public void LaterActivityClearsOrphanChoice(string kind)
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("fixture.jsonl");
        File.WriteAllText(path, """{"type":"response_item","payload":{"type":"function_call","name":"request_user_input","call_id":"one"}}""" + "\n");
        var reader = new RolloutStatusReader();
        Assert.Equal(ConversationStatus.Waiting, reader.Read(path).Status);
        File.AppendAllText(path, (kind == "user"
            ? """{"type":"response_item","payload":{"type":"message","role":"user","content":"fixture"}}"""
            : $$$"""{"type":"event_msg","payload":{"type":"{{{kind}}}"}}""") + "\n");
        Assert.NotEqual(ConversationStatus.Waiting, reader.Read(path).Status);
    }

    [Fact]
    public void OversizedRecordKeepsChoice()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("fixture.jsonl");
        File.WriteAllText(path, """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"AskUserQuestion","id":"one"}]}}""" + "\n");
        var reader = new RolloutStatusReader();
        reader.Read(path, TargetApp.Claude);
        Assert.Equal("one", reader.Pending(path, ConversationStatus.Waiting)?.CallId);
        File.AppendAllText(path, new string('x', 256 * 1024 + 1) + "\n");
        reader.Read(path, TargetApp.Claude);
        Assert.Equal("one", reader.Pending(path, ConversationStatus.Waiting)?.CallId);
        File.AppendAllText(path, """{"type":"assistant","message":{"content":"Fixture."}}""" + "\n");
        reader.Read(path, TargetApp.Claude);
        Assert.Equal("one", reader.Pending(path, ConversationStatus.Waiting)?.CallId);
    }

    [Fact]
    public async Task ClosedAppQuestionsSortAsIdleWithoutChangingApprovalEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var choice = new Conversation(TargetApp.Nimbalyst, "one", "Fixture", ConversationStatus.Waiting, now.AddMinutes(-3));
        choice = choice with { RecordedAsk = new("one", AskKind.Choice, 1) };
        var approval = choice with { Id = "two", RecordedAsk = null };
        var open = choice with { Id = "three", Status = ConversationStatus.Completed, Activity = now, CompletedAt = now };
        open = open with { RecordedAsk = new("three", AskKind.Open, 1) };
        var idle = new Conversation(TargetApp.Codex, "four", "Fixture", ConversationStatus.Idle, now.AddMinutes(-1));
        bool? running = false;
        await using var service = new ConversationService([new AnswerSource(choice.App, [choice, approval, open]), new AnswerSource(idle.App, [idle])], clock: () => now)
            { AppRunning = app => app == choice.App ? running : true };
        var closed = await service.ReadOnceAsync();
        Assert.Equal(new[] { open.Key, idle.Key, choice.Key, approval.Key }, closed.Visible.Select(c => c.Key));
        Assert.All(closed.Visible, c => Assert.Null(c.Ask));
        Assert.Equal((0, 2), closed.AskCounts[choice.App]);
        Assert.Same(choice.RecordedAsk, closed.Recent.Single(c => c.Key == choice.Key).RecordedAsk);
        Assert.Equal(AskKind.Approval, closed.Recent.Single(c => c.Key == approval.Key).RawAsk?.Kind);
        foreach (var state in new bool?[] { true, null })
        {
            running = state;
            var active = await service.ReadOnceAsync();
            Assert.Equal((3, 2), active.AskCounts[choice.App]);
            Assert.Equal(idle.Key, active.Visible.Last().Key);
        }
    }

    private sealed class AnswerSource(TargetApp app, System.Collections.Immutable.ImmutableArray<Conversation> items) : IConversationSource
    {
        public TargetApp App => app;
        public ConversationResult Read() => new(items, false);
    }

    [Fact]
    public void TrayRolesCanReportAnInstallationAlreadyInProgress()
    {
        var source = File.ReadAllText(Path.Combine(LanguageTableTests.RepoRoot(), "src", "AiKeypad", "MicroTrayIcon.cs"));
        Assert.DoesNotContain("_divisionItem.Enabled = _startMenu.Enabled = !_panel.RolesBusy", source);
        PresentationTests.Sta(() =>
        {
            var previous = Loc.Choice;
            try
            {
                foreach (var (language, expected) in new[] { (UiLanguage.Chinese, "正在安装，稍等一下。"), (UiLanguage.English, "Still installing. One moment.") })
                {
                    Loc.Choose(language);
                    string? notice = null;
                    var changed = 0;
                    MicroTrayIcon.ChangeRoles(true, () => changed++, text => notice = text);
                    Assert.Equal(expected, notice);
                    Assert.Equal(0, changed);
                    MicroTrayIcon.ChangeRoles(false, () => changed++, _ => Assert.Fail("Unexpected installation notice"));
                    Assert.Equal(1, changed);
                }
            }
            finally { Loc.Choose(previous); }
        });
    }

    [Fact]
    public void RenderClosedAndRunningAppQuestions()
    {
        PresentationTests.Sta(() =>
        {
            var previous = Loc.Choice;
            Motion.Override = false;
            try
            {
                foreach (var english in new[] { false, true })
                foreach (var palette in new[] { "green", "graphite" })
                foreach (var closed in new[] { false, true })
                {
                    Loc.Choose(english ? UiLanguage.English : UiLanguage.Chinese);
                    Theme.Apply(palette);
                    var view = english ? FixtureEn.Panel() : Fixture.Panel();
                    var c = view.Conversations.First(chat => chat.App == TargetApp.Nimbalyst);
                    var ask = new PendingAsk("fixture", AskKind.Choice, 1);
                    c = c with { Title = english ? "Layout" : "核对页面排版", Status = ConversationStatus.Waiting,
                        RecordedAsk = ask, AppClosed = closed };
                    var recent = view.Conversations.First(chat => chat.App == TargetApp.Codex) with
                        { Status = ConversationStatus.Idle, Activity = c.Activity.AddMinutes(1) };
                    view.Conversations = ConversationRules.SelectResolved([c, recent]);
                    view.Render();
                    var rows = Logical(view).OfType<Button>().Where(b => b.DataContext is Conversation).ToArray();
                    Assert.Equal((closed ? recent : c).Key, ((Conversation)rows[0].DataContext).Key);
                    var row = rows.Single(b => ((Conversation)b.DataContext).Key == c.Key);
                    Assert.Equal(!closed, AutomationProperties.GetName(row).Contains(Loc.Get("answer.needsAnswer"), StringComparison.Ordinal));
                    string? opened = null;
                    view.OpenConversation = chat => opened = chat.Key;
                    Click(row);
                    Assert.Null(opened);
                    Assert.Equal(c.Key, view.State.Expanded);
                    Click(Assert.IsAssignableFrom<Button>(row.Tag));
                    Assert.Equal(c.Key, opened);
                    PresentationTests.Save($"{(english ? "en" : "zh")}-{palette}-{(closed ? "closed" : "running")}", view, "answer1-fix2");
                }
            }
            finally { Motion.Override = null; Loc.Choose(previous); Theme.Apply("green"); }
        });
    }

    [Fact]
    public void OversizedRecordRecoversOnlyAfterCompleteNewMessage()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("fixture.jsonl");
        File.WriteAllText(path, """{"type":"assistant","message":{"content":"Fixture?"}}""" + "\n");
        var reader = new RolloutStatusReader();
        reader.Read(path, TargetApp.Claude);
        Assert.Equal(AskKind.Open, reader.Pending(path, ConversationStatus.Completed)?.Kind);
        File.AppendAllText(path, new string('x', 256 * 1024 + 1) + "\n");
        reader.Read(path, TargetApp.Claude);
        Assert.Null(reader.Pending(path, ConversationStatus.Completed));
        File.AppendAllText(path, """{"type" : "assistant","message":{"content":"Fixture?"}}""");
        reader.Read(path, TargetApp.Claude);
        Assert.Null(reader.Pending(path, ConversationStatus.Completed));
        File.AppendAllText(path, "\n");
        reader.Read(path, TargetApp.Claude);
        Assert.Equal(AskKind.Open, reader.Pending(path, ConversationStatus.Completed)?.Kind);
    }

    [Fact]
    public void InitialReadOfFiftyMiBDoesNotAllocatePerUnrelatedRecord()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("fixture.jsonl");
        var line = "{\"type\" : \"irrelevant\",\"padding\":\"" + new string('x', 980) + "\"}\n";
        using (var file = File.CreateText(path))
        {
            while (file.BaseStream.Position < 50L * 1024 * 1024) file.Write(line);
            file.WriteLine("""{"type" : "assistant","message":{"content":"Fixture?"}}""");
        }
        new RolloutStatusReader().Read(path, TargetApp.Claude);
        var reader = new RolloutStatusReader();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var before = GC.GetAllocatedBytesForCurrentThread();
        reader.Read(path, TargetApp.Claude);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        Console.WriteLine($"A13 bytes={new FileInfo(path).Length} elapsedMs={elapsed.TotalMilliseconds:F2} allocated={allocated}");
        Assert.NotNull(reader.Pending(path, ConversationStatus.Completed));
        Assert.True(allocated < 20 * 1024 * 1024, $"A13 elapsedMs={elapsed.TotalMilliseconds:F2} allocated={allocated}");
    }

    [Fact]
    public void OpenVisibilityExpiresWithoutDestroyingRawEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var c = Claude with { CompletedAt = now.AddHours(-23) };
        var evidence = new PendingAsk("1", AskKind.Open, 1);
        c = c with { RecordedAsk = evidence };
        Assert.NotNull(ConversationRules.Resolve(c, new Dictionary<string, DateTimeOffset>(), now).Ask);
        Assert.Null(ConversationRules.Resolve(c, new Dictionary<string, DateTimeOffset>(), now.AddHours(2)).Ask);
        var opened = ConversationRules.Resolve(c, new Dictionary<string, DateTimeOffset> { [c.Key] = now }, now);
        Assert.Null(opened.Ask);
        Assert.Same(evidence, opened.RecordedAsk);
    }

    [Theory]
    [InlineData("A2", "MainWindow.xaml.cs", "requireMatch: true")]
    [InlineData("A6", "MainWindow.xaml.cs", "ToggleDivision() => ReportRoles")]
    [InlineData("A10", "MainWindow.xaml.cs", "var task = _runner.RunAsync(ActionTarget(), action)")]
    [InlineData("A11", "GuideView.cs", "_rolesResult = _host.ApplyRoles(_roleMode)")]
    [InlineData("A14", "WindowsServices.cs", "EscapeHeld(")]
    public void ReplacedEntryPointIsGone(string item, string file, string obsolete)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src", "AiKeypad", file));
        Assert.False(File.ReadAllText(path).Contains(obsolete, StringComparison.Ordinal), item);
    }

    [Fact]
    public void ExpandedApprovalHidesOtherRowsAndCollapsedShowsRemainingWaits()
    {
        PresentationTests.Sta(() =>
        {
            var view = Fixture.Panel();
            var c = view.Conversations.First();
            view.Conversations = [c, .. Enumerable.Range(1, 4).Select(i => c with
                { Id = $"fixture-{i}", Title = $"Fixture {i}", Status = i <= 2 ? ConversationStatus.Waiting : ConversationStatus.Idle })];
            var others = view.Conversations.Skip(1).Select(chat => chat.Title).ToArray();
            int VisibleOthers() => Logical(view).OfType<TextBlock>().Count(t => others.Contains(t.Text));
            view.Render();
            Assert.Equal(4, VisibleOthers());
            Expand(view, c);
            Assert.Equal(0, VisibleOthers());
            Expand(view, c);
            Assert.Equal(4, VisibleOthers());
            view.State.Collapsed = true;
            view.Render();
            Assert.Contains(Logical(view).OfType<TextBlock>(), t => t.Text == Loc.Format("answer.more", 2));
            var row = Logical(view).OfType<Button>().Single(b => b.DataContext is Conversation chat && chat.Key == c.Key && b.Tag is Button);
            Assert.EndsWith($"{Loc.Get("answer.needsApproval")} {Loc.Format("answer.more", 2)}", AutomationProperties.GetName(row));
        });
    }

    private static void CheckContrast(TextBlock label, string name)
    {
        if (label.Foreground is not SolidColorBrush foreground) return;
        Brush? background = null;
        for (var current = VisualTreeHelper.GetParent(label); current is not null && background is null; current = VisualTreeHelper.GetParent(current))
        {
            var brush = (current as Border)?.Background;
            if (brush is SolidColorBrush { Color.A: 255 } or GradientBrush) background = brush;
        }
        var colors = background switch
        {
            SolidColorBrush solid => new[] { solid.Color },
            GradientBrush gradient => gradient.GradientStops.Select(stop => stop.Color).ToArray(),
            _ => Array.Empty<Color>()
        };
        Assert.NotEmpty(colors);
        foreach (var color in colors)
            Assert.True(Theme.Contrast(foreground.Color.ToString(), color.ToString()) >= 4.5,
                $"{name}: {foreground.Color} / {color}");
    }

    private static void Expand(PanelView view, Conversation c)
    {
        Click(Logical(view).OfType<Button>().Single(b => b.Tag is Button && b.DataContext is Conversation chat && chat.Key == c.Key));
    }
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static IEnumerable<DependencyObject> Logical(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        foreach (var descendant in Logical(child)) yield return descendant;
    }
}
