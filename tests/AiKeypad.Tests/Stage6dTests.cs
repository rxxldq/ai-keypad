using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using AiKeypad;

namespace AiKeypad.Tests;

internal sealed class FakeGuideHost : IGuideHost
{
    internal PanelSettings Current = new(Division: false) { GuideSeen = false };
    internal GuideFacts Detected = new([]);
    internal bool Startup;
    internal readonly List<string> Calls = [], Links = [], Copies = [], Statuses = [];
    internal OpenResult Result = new(true, "ok");
    public PanelSettings Settings => Current;
    public void SaveSettings(PanelSettings settings) { Current = settings; Calls.Add("save"); }
    internal RolesInstallResult? RoleResult;
    public Task<RolesInstallResult?> ApplyRolesAsync(DivisionStartMode? mode)
    {
        if (RoleResult is null || RoleResult.Errors.Count == 0 && (mode is null || RoleResult.Succeeded))
            Current = Current with { Division = mode is not null, DivisionStart = mode ?? Current.DivisionStart };
        Calls.Add("division:" + mode);
        return Task.FromResult<RolesInstallResult?>(RoleResult ?? new(1, 0, [], false));
    }
    public void SetTheme(string theme) { Theme.Apply(theme); Current = Current with { Theme = theme }; Calls.Add("theme:" + theme); }
    public void SetLanguage(UiLanguage language) { Loc.Choose(language); Current = Current with { Language = Loc.StoredName(language) }; Calls.Add("lang:" + language); }
    public void OpenLicense() => Calls.Add("license");
    public void ApplyAppChoice(IReadOnlyCollection<TargetApp> selected) { Current = AppChoice.Apply(Current, selected); Calls.Add("apps:" + string.Join(",", selected.Select(a => a.Id).Order())); }
    public IReadOnlyList<AppDefinition> InstalledApps => Detected.Apps.Select(a => a.App).ToArray();
    internal bool Desktop; internal int DesktopReads;
    public bool DesktopIconOn { get { DesktopReads++; return Desktop; } }
    public bool? SetDesktopIcon(bool enabled) { ApplyPlace(enabled, null); return Desktop; }
    public void ApplyPlace(bool? desktopIcon, bool? taskbarIcon) { if (desktopIcon is { } d) Desktop = d; if (taskbarIcon is { } t) Current = Current with { TaskbarIcon = t }; Calls.Add("place:" + (desktopIcon?.ToString() ?? "-") + "," + (taskbarIcon?.ToString() ?? "-")); }
    public GuideFacts Facts() => Detected;
    public bool StartupEnabled => Startup;
    public void SetStartup(bool enabled) { Startup = enabled; Calls.Add("startup:" + enabled); }
    public void TurnOnUsage() => Calls.Add("usage");
    public void Recheck() => Calls.Add("recheck");
    public Task<OpenResult> OpenInAsync(TargetApp app, string text) { Calls.Add("open:" + app); Copies.Add(text); return Task.FromResult(Result); }
    public Task CopyAsync(string text) { Calls.Add("copy"); Copies.Add(text); return Task.CompletedTask; }
    public Task OpenLinkAsync(string link) { Links.Add(link); return Task.CompletedTask; }
    public void Status(string text) => Statuses.Add(text);
    public UpdateState Update { get; set; } = new(UpdateStage.None);
    public void CheckForUpdate() => Calls.Add("update");
    public void SetAutoUpdateCheck(bool enabled) { Current = Current with { AutoUpdateCheck = enabled }; Calls.Add("autoUpdate:" + enabled); }
}

internal static class GuideFixture
{
    internal static AppDefinition App(TargetApp id) => AppCatalog.BuiltIn(id)!;
    internal static GuideFacts Facts(bool login = true, bool claudeUsage = false) => new([
        new(App(TargetApp.Claude), AppReadiness.Ready, true, true, claudeUsage ? UsageState.Working : UsageState.Off),
        new(App(TargetApp.Codex), login ? AppReadiness.Ready : AppReadiness.NeedsLogin, login, true, UsageState.Working),
        new(App(TargetApp.Nimbalyst), AppReadiness.Ready, true, true, UsageState.None)]);
    internal static ImmutableArray<WorkGroup> Single(bool plan = true) => [
        FixtureEn.Groups[0] with { Assignments = [], PlanSteps = plan ? FixtureEn.Groups[0].PlanSteps : [], PlanTotal = plan ? 4 : 0, PlanDone = plan ? 2 : 0 },
        FixtureEn.Groups[1] with { Assignments = [] }];
    internal static void Invoke(GuideView view, string name, params object[] args) =>
        typeof(GuideView).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(view, args);
    // The visual tree of a view exists only after layout; the view is hosted in a window-sized root for a moment and taken out again.
    internal static List<DependencyObject> Laid(FrameworkElement view)
    {
        var root = PresentationTests.RenderRoot(view, view.Width + 22); PresentationTests.Layout(root);
        var all = PresentationTests.Tree(root).ToList(); ((Border)root).Child = null; return all;
    }
    internal static string Texts(FrameworkElement root) => string.Join("\n", Laid(root).OfType<TextBlock>().Select(t => t.Text));
}

[Collection("Presentation")]
public sealed class Stage6dTests
{
    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null && !File.Exists(Path.Combine(d.FullName, "build.ps1"))) d = d.Parent; return d!.FullName;
    }
    private static void English(Action action)
    {
        Loc.Choose(UiLanguage.English, "en-US");
        try { action(); } finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); }
    }
    private static GuideView NewView(FakeGuideHost host, string issues = "") => new(host, new GuideLinks("", issues), "1.0.0", "Windows 11");

    // ---- first run and upgrade ----
    [Fact]
    public void MissingSettingsFileIsAFirstRunWithKeypadOnlyAndALegacyFileKeepsDivisionAndSkipsTheTutorial()
    {
        using var f = new ServiceFiles(); var store = new SettingsStore(f.FilePath("settings.json"));
        var first = store.Load(); Assert.False(first.Division); Assert.False(first.GuideSeen); Assert.True(GuideFlow.ShowAtStartup(first));
        File.WriteAllText(f.FilePath("settings.json"), "{\"theme\":\"pink\"}");
        var old = store.Load(); Assert.True(old.Division); Assert.True(old.GuideSeen); Assert.False(GuideFlow.ShowAtStartup(old));
    }
    [Fact]
    public void GuideFlagsRoundTripAndKeepUnknownFields()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("settings.json"); var store = new SettingsStore(path);
        File.WriteAllText(path, "{\"other\":7}");
        store.Save(store.Load() with { GuideSeen = true, DivisionSeen = true, SkillHintDismissed = true, Division = true });
        var again = store.Load(); Assert.True(again.GuideSeen && again.DivisionSeen && again.SkillHintDismissed && again.Division);
        Assert.Contains("\"other\"", File.ReadAllText(path));
    }

    // ---- page order and facts ----
    [Fact]
    public void TheTutorialIsFourPagesInAFixedOrderAndDivisionIsNotOneOfThem()
    {
        Assert.Equal([GuidePage.Apps, GuidePage.Place, GuidePage.HowTo, GuidePage.Tips], GuideFlow.Main.ToArray());
        Assert.DoesNotContain(GuidePage.Division, GuideFlow.Main);
    }
    [Fact]
    public void FactsOnlyStateWhatWasDetected()
    {
        var claude = GuideFixture.App(TargetApp.Claude); var codex = GuideFixture.App(TargetApp.Codex);
        var none = new ConversationSnapshot([], [], []);
        var quotas = new QuotaSnapshot([new(TargetApp.Codex, 40, 20, null, null, DateTimeOffset.Now, false, 0)], null);
        var loaded = GuideFacts.Build([claude, codex], none, quotas, true, false);
        Assert.Equal(AppReadiness.NeedsLogin, loaded.Apps[0].State); Assert.Equal(UsageState.Off, loaded.Apps[0].Usage); Assert.Equal(UsageState.Working, loaded.Apps[1].Usage);
        Assert.Equal(AppReadiness.Checking, GuideFacts.Build([claude], none, quotas, false, false).Apps[0].State);
        var unreadable = GuideFacts.Build([claude], new([], [], [TargetApp.Claude]), quotas, true, true);
        Assert.Equal(AppReadiness.CannotRead, unreadable.Apps[0].State); Assert.Equal(UsageState.Waiting, unreadable.Apps[0].Usage);
        var withChats = GuideFacts.Build([claude], new([new(TargetApp.Claude, "a", "t", ConversationStatus.Idle, DateTimeOffset.Now)], [], []), quotas, true, true);
        Assert.Equal(AppReadiness.Ready, withChats.Apps[0].State);
        Assert.Empty(GuideFacts.Build([], none, quotas, true, false).Apps);
    }

    // ---- prompts ----
    [Fact]
    public void GuidePromptsUsePublicNamesAndOnlyCountCustomApps()
    {
        English(() => Check("1 other app was added manually"));
        Check("另有 1 个自行添加的应用");
        static void Check(string count)
        {
            var privateName = string.Concat("fixture-user", "@", "example.invalid");
            var claude = GuideFixture.App(TargetApp.Claude) with { DisplayName = privateName };
            var custom = new AppDefinition(new("fixture-custom"), "Private editor name") { Manual = true };
            var facts = new GuideFacts([new(claude, AppReadiness.NeedsLogin, false, true, UsageState.Off),
                new(custom, AppReadiness.Ready, false, true, UsageState.None)]);
            var setup = GuidePrompt.Setup(facts, "1.0.0", "Windows 11");
            var skill = GuidePrompt.Skill(claude.Id);
            Assert.DoesNotContain(privateName, setup);
            Assert.DoesNotContain(custom.DisplayName, setup);
            Assert.Contains("Claude", setup);
            Assert.Contains(count, setup);
            Assert.DoesNotContain(privateName, skill);
            Assert.Contains("Claude", skill);
        }
    }

    [Fact]
    public void PromptsHideTheDocsLineWhileTheAddressIsEmptyAndRenumber()
    {
        var facts = GuideFixture.Facts(login: false);
        var without = GuidePrompt.Setup(facts, "1.0.0", "Windows 10.0.19045", "");
        Assert.DoesNotContain("()", without); Assert.DoesNotContain("（）", without); Assert.DoesNotContain("{", without); Assert.DoesNotContain("@", without);
        var with = GuidePrompt.Setup(facts, "1.0.0", "Windows 10.0.19045", "https://example.org/docs");
        Assert.Contains("https://example.org/docs", with); Assert.True(with.Split('\n').Length > without.Split('\n').Length);
        var numbers = Regex.Matches(without, @"^(\d+)[\.、]", RegexOptions.Multiline).Select(m => int.Parse(m.Groups[1].Value)).ToArray();
        Assert.NotEmpty(numbers); Assert.Equal(Enumerable.Range(1, numbers.Length), numbers);
        Assert.Contains("1.0.0", without); Assert.Contains("Codex", without);
        Assert.DoesNotContain(Environment.UserName, without, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain(":\\", without);
    }
    [Fact]
    public void ChineseSetupPromptWordsAreTheOnesInTheDocWhenTheDocIsPresent()
    {
        var doc = Path.Combine(Repo(), "docs", "ai-setup-prompt.md"); if (!File.Exists(doc)) return;
        var text = File.ReadAllText(doc).Replace("\r\n", "\n");
        foreach (var line in GuidePrompt.Template(GuidePrompt.Kind.Setup, true).Replace("\r\n", "\n").Split('\n').Where(l => l.Length > 12 && !l.StartsWith('@') && !l.Contains('{')))
            Assert.Contains(line.Trim(), text);
    }
    [Fact]
    public void EnglishPromptsAreEnglishAndPickTheHostRepository()
    {
        English(() =>
        {
            var setup = GuidePrompt.Setup(GuideFixture.Facts(), "1.0.0", "Windows 11", ""); Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", setup);
            var claude = GuidePrompt.Skill(TargetApp.Claude); var nimbalyst = GuidePrompt.Skill(TargetApp.Nimbalyst);
            Assert.Contains("manager-worker-policy", claude); Assert.DoesNotContain("manager-worker-policy-nimbalyst", claude); Assert.Contains("manager-worker-policy-nimbalyst", nimbalyst);
            Assert.DoesNotContain("{", claude); Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", nimbalyst);
        });
    }

    // ---- addresses ----
    [Fact]
    public void OnlyTheFixedAddressesMayBeOpenedAndEmptyOnesDisappear()
    {
        Assert.Equal([PublicLinks.Download, "https://github.com/rxxldq", PublicLinks.Website, PublicLinks.Contact, PublicLinks.Node, "https://nimbalyst.com/", "https://github.com/gantrol/codex-micro-monitor", "https://github.com/rxxldq/manager-worker-policy", "https://github.com/rxxldq/manager-worker-policy-nimbalyst"], PublicLinks.Whitelist("", ""));
        Assert.Contains("https://example.org/issues", PublicLinks.Whitelist("", "https://example.org/issues"));
        Assert.True(OpenLinks.IsAllowed("https://github.com/rxxldq")); Assert.False(OpenLinks.IsAllowed("https://github.com/rxxldq" + ".example.net")); Assert.False(OpenLinks.IsAllowed("https://github.com/rxxldq/other"));
        Assert.False(OpenLinks.IsAllowed("")); Assert.False(OpenLinks.IsAllowed("https://github.com/gantrol"));
        Assert.Equal("https://github.com/rxxldq/ai-keypad#readme", PublicLinks.DocsUrl); Assert.Equal("https://github.com/rxxldq/ai-keypad/issues", PublicLinks.IssuesUrl);
    }

    // ---- the window ----
    [Fact]
    public void NavigationFollowsTheFourPagesAndTheLastOneClosesAndMarksSeen()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Detected = GuideFixture.Facts() }; var view = NewView(host);
            Assert.Equal(GuidePage.Apps, view.Page);
            view.Next(); Assert.Equal(GuidePage.Place, view.Page); view.Next(); Assert.Equal(GuidePage.HowTo, view.Page); view.Next(); Assert.Equal(GuidePage.Tips, view.Page);
            view.Back(); Assert.Equal(GuidePage.HowTo, view.Page);
            view.Next(); var closed = false; view.Finished = () => closed = true; view.Next(); Assert.True(closed); Assert.True(host.Settings.GuideSeen);
        });
    }

    [Fact]
    public async Task TutorialDistinguishesMissingAndUnreadableData()
    {
        using var files = new ServiceFiles();
        var database = files.FilePath("state.sqlite");
        await using var source = new ConversationService([new CodexConversationSource(database)]);
        var codex = GuideFixture.App(TargetApp.Codex);
        var quota = new QuotaSnapshot([], null);
        var missing = await source.ReadOnceAsync();
        Assert.Equal(AppReadiness.NeedsLogin, GuideFacts.Build([codex], missing, quota, true, false).Apps[0].State);
        File.WriteAllText(database, "unreadable database fixture");
        var damaged = await source.ReadOnceAsync();
        Assert.Equal(AppReadiness.CannotRead, GuideFacts.Build([codex], damaged, quota, true, false).Apps[0].State);
    }

    [Fact]
    public void CopyOnlyPromptsUseTheirOwnInstructions()
    {
        PresentationTests.Sta(() => English(() =>
        {
            var app = AppCatalog.BuiltIns.First(a => !a.Has(AppCapability.OpenLinks) && !a.Manual);
            var host = new FakeGuideHost { Detected = new([new(app, AppReadiness.Recognized, false, false, UsageState.None)]) };
            var view = NewView(host);
            GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Setup);
            Assert.Contains("Copy this text, then paste it into your AI.", GuideFixture.Texts(view));
        }));
    }

    [Fact]
    public void RefreshKeepsUnchangedGuideTreeAndPreservesPromptScrollOnChanges()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Detected = GuideFixture.Facts() };
            var view = NewView(host);
            GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Setup);
            var root = PresentationTests.RenderRoot(view, view.Width + 22);
            PresentationTests.Layout(root);
            var scroll = PresentationTests.Tree(view).OfType<ScrollViewer>().First();
            scroll.ScrollToVerticalOffset(90);
            root.UpdateLayout();
            var offset = scroll.VerticalOffset;
            Assert.True(offset > 0);
            view.Refresh();
            Assert.Same(scroll, PresentationTests.Tree(view).OfType<ScrollViewer>().First());
            host.Detected = GuideFixture.Facts(login: false);
            view.Refresh();
            PresentationTests.Layout(root);
            root.UpdateLayout();
            Assert.Equal(offset, PresentationTests.Tree(view).OfType<ScrollViewer>().First().VerticalOffset, 1);
            ((Border)root).Child = null;
        });
    }

    [Fact]
    public void GuideEnterInvokesTheFocusedButton()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Current = new(Division: true), Detected = GuideFixture.Facts() };
            var view = NewView(host);
            view.Show(GuidePage.DivisionIntro);
            var button = GuideFixture.Laid(view).OfType<Button>().Single(b => AutomationProperties.GetName(b) == Loc.Get("guide.btn.notNow"));
            Assert.True(button.Focusable);
            view.HandleKey(Key.Enter, button);
            Assert.True(host.Current.SkillHintDismissed);
            Assert.Empty(host.Copies);
        });
    }
    [Fact]
    public void PreviewShowsTheExactTextAndSendsItToTheFirstApp()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Detected = GuideFixture.Facts() }; var view = NewView(host);
            GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Setup);
            Assert.Equal(GuidePage.Prompt, view.Page);
            Assert.Contains(GuideFixture.Laid(view).OfType<TextBlock>(), t => t.Text == view.PromptText);
            Assert.Equal(GuidePrompt.Setup(host.Detected, "1.0.0", "Windows 11", ""), view.PromptText);
            view.HandleKey(Key.Enter); Assert.True(SpinWait.SpinUntil(() => host.Calls.Contains("open:" + TargetApp.Claude), 3000));
            Assert.Equal(view.PromptText, host.Copies[0]);
        });
    }
    [Fact]
    public void AFailedOpenKeepsThePageAndEscapeClosesAndMarksSeen()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Detected = GuideFixture.Facts(), Result = new(false, "copied long text") }; var view = NewView(host);
            GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Skill);
            view.HandleKey(Key.Enter); Assert.True(SpinWait.SpinUntil(() => host.Calls.Any(c => c.StartsWith("open:")), 3000));
            Assert.Equal(GuidePage.Prompt, view.Page);
            var closed = false; view.Finished = () => closed = true; Assert.True(view.HandleKey(Key.Escape)); Assert.True(closed); Assert.True(host.Settings.GuideSeen);
            Assert.Equal(GuideKeyAction.Close, GuideKeys.Map(Key.Escape, GuidePage.Place)); Assert.Equal(GuideKeyAction.Toggle, GuideKeys.Map(Key.Space, GuidePage.Apps)); Assert.Equal(GuideKeyAction.None, GuideKeys.Map(Key.Down, GuidePage.HowTo));
        });
    }
    [Fact]
    public void AutomaticWindowNeverTakesTheFocusAndNotNowHidesTheHintForGood()
    {
        Assert.False(GuideWindow.ShouldActivate(true)); Assert.True(GuideWindow.ShouldActivate(false));
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Current = new PanelSettings(Division: true) { GuideSeen = true } }; var view = NewView(host);
            Assert.True(GuideFlow.ShowSkillHint(host.Settings, false)); view.Show(GuidePage.Division); view.Finished = () => { };
            GuideFixture.Invoke(view, "LeaveDivision");
            Assert.True(host.Settings.SkillHintDismissed); Assert.False(GuideFlow.ShowSkillHint(host.Settings, false));
            Assert.False(GuideFlow.ShowSkillHint(new PanelSettings(Division: true) { DivisionSeen = true }, false)); Assert.False(GuideFlow.ShowSkillHint(new PanelSettings(Division: true), true)); Assert.False(GuideFlow.ShowSkillHint(new PanelSettings(Division: false), false));
        });
    }
    [Fact]
    public void AboutShowsCreditsAndOnlyShowsTheFeedbackLinkWhenPresent()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost(); var three = NewView(host); three.Show(GuidePage.About); var four = NewView(host, "https://example.org/issues"); four.Show(GuidePage.About);
            Assert.DoesNotContain(Loc.Get("guide.about.feedback"), GuideFixture.Texts(three));
            Assert.Contains(Loc.Get("guide.about.feedback"), GuideFixture.Texts(four));
            Assert.Contains(Loc.Get("guide.about.copyright"), GuideFixture.Texts(four));
            Assert.Equal("1.2.0", GuideView.VersionText()); Assert.Contains("1.0.0", GuideFixture.Texts(three)); Assert.Contains("GPL-3.0", GuideFixture.Texts(three));
        });
    }
    [Fact]
    public void SkillDetectorLooksAtFolderNamesOnly()
    {
        var found = new SkillDetector(() => "H", root => root.Contains(".codex") ? ["x", "manager-worker-policy"] : []);
        Assert.True(found.IsInstalled()); Assert.False(new SkillDetector(() => "H", _ => ["other"]).IsInstalled()); Assert.False(new SkillDetector(() => "", _ => ["manager-worker-policy"]).IsInstalled());
    }

    // ---- open with text ----
    private sealed class Desktop : IDesktopActions
    {
        internal readonly List<string> Links = [], Copies = [];
        public Task OpenLinkAsync(string link) { Links.Add(link); return Task.CompletedTask; }
        public Task CopyTextAsync(string text) { Copies.Add(text); return Task.CompletedTask; }
        public Task<bool> FocusExistingAsync(TargetApp app) => Task.FromResult(true);
    }
    [Fact]
    public async Task PrefilledOpenUsesTheLinkForShortTextAndCopiesLongText()
    {
        var desktop = new Desktop(); var service = new OpenActionService(desktop);
        var ok = await service.OpenPrefilledAsync(TargetApp.Claude, "short text", "Claude"); Assert.True(ok.Success); Assert.Single(desktop.Links); Assert.StartsWith("claude://", desktop.Links[0]);
        var tooLong = await service.OpenPrefilledAsync(TargetApp.Codex, new string('a', 9000), "Codex"); Assert.False(tooLong.Success); Assert.Single(desktop.Links); Assert.Single(desktop.Copies); Assert.Contains("Codex", tooLong.Status);
    }

    // ---- no-division mode ----
    [Theory]
    [InlineData("Unconfirmed", WorkStatus.Unconfirmed, false)]
    [InlineData("Confirmed", WorkStatus.Unconfirmed, false)]
    [InlineData("Confirmed", WorkStatus.Active, true)]
    [InlineData("Inferred", WorkStatus.Done, true)]
    public void DivisionNeedsASecondExecutorWithExecutionEvidence(string link, string status, bool division)
    {
        var group = FixtureEn.Groups.First(g => !g.Assignments.IsEmpty);
        var assignment = group.Assignments[0] with { Link = Enum.Parse<WorkLink>(link), Status = status, StartedAt = null, EndedAt = null };
        Assert.Equal(division, WorkModeRules.HasDivision([group with { Assignments = [assignment] }]));
    }

    [Fact]
    public void UntitledConversationStaysEmptyInTheCacheAndCannotProveApprovalIdentity()
    {
        using var files = new ServiceFiles();
        files.Json("local_fixture.json", new { sessionId = "fixture" });
        var source = new ClaudeConversationSource(files.Root, files.FilePath("runtime"));
        var conversation = Assert.Single(source.Read().Items);
        Assert.Empty(conversation.Title);
        Assert.Equal(IdentityResult.Unknown, ConversationIdentity.Check(conversation, ["Another title - Claude"], [conversation]));
        PresentationTests.Sta(() =>
        {
            var panel = FixtureEn.Panel();
            panel.Conversations = [conversation];
            panel.Recent = [conversation];
            panel.Render();
            var chinese = Loc.Get("conv.untitled");
            Assert.Contains(chinese, GuideFixture.Texts(panel));
            English(() =>
            {
                Assert.Same(conversation, Assert.Single(source.Read().Items));
                panel.Render();
                Assert.Contains("Untitled chat", GuideFixture.Texts(panel));
                Assert.DoesNotContain(chinese, GuideFixture.Texts(panel));
            });
        });
    }

    [Fact]
    public void ModeRulesRequireObservedOrInferredDivisionInCurrentGroups()
    {
        Assert.False(WorkModeRules.HasDivision(GuideFixture.Single()));
        Assert.True(WorkModeRules.HasDivision(FixtureEn.Groups));
        Assert.False(WorkModeRules.HasDivision([]));
    }
    [Fact]
    public void ProgressWindowShowsTitleFullPlanOrTheNoPlanLineAndNoSwitch()
    {
        PresentationTests.Sta(() =>
        {
            var view = new WorkView { Progress = true, Groups = GuideFixture.Single() }; view.Render();
            Assert.Contains(Loc.Get("work.progress.title"), GuideFixture.Texts(view)); Assert.Contains("Design the UI", GuideFixture.Texts(view)); Assert.Equal(GuideView.ShellWidth - 22, view.Width);
            Assert.DoesNotContain(Loc.Get("work.brief"), GuideFixture.Texts(view)); Assert.DoesNotContain(Loc.Get("work.detailed"), GuideFixture.Texts(view));
            view.Groups = GuideFixture.Single(plan: false); view.Render(); Assert.Contains(Loc.Get("work.progress.noPlan"), GuideFixture.Texts(view));
            view.Groups = []; view.Render(); Assert.Contains(Loc.Get("work.empty"), GuideFixture.Texts(view));
        });
    }
    [Fact]
    public void PanelInlineShowsPlanProgressOnlyInProgressModeAndTheRoundKeyIsRenamed()
    {
        PresentationTests.Sta(() =>
        {
            var panel = FixtureEn.Panel(); panel.DivisionEnabled = true; panel.Groups = GuideFixture.Single(plan: false);
            Assert.True(panel.ProgressMode); panel.State.Toggle(FixtureEn.Conversations[1].Key); panel.Render();
            Assert.DoesNotContain(Loc.Get("work.progress.noPlan"), GuideFixture.Texts(panel));
            Assert.Contains(GuideFixture.Laid(panel).OfType<Button>(), b => AutomationProperties.GetName(b) == Loc.Get("work.progress.title"));
            panel.Groups = FixtureEn.Groups; Assert.False(panel.ProgressMode);
        });
    }
    [Fact]
    public void RerenderingKeepsTheScrollOffset()
    {
        PresentationTests.Sta(() =>
        {
            var many = Enumerable.Range(0, 12).Select(i => GuideFixture.Single()[0] with { Key = "Claude:" + i, Title = "Task " + i }).ToImmutableArray();
            var view = new WorkView { Progress = true, Groups = many }; view.Render(300);
            var root = PresentationTests.RenderRoot(view, view.Width + 22); PresentationTests.Layout(root);
            var scroll = PresentationTests.Tree(view).OfType<ScrollViewer>().First(); scroll.ScrollToVerticalOffset(120); root.UpdateLayout(); Assert.True(scroll.VerticalOffset > 50);
            var before = scroll.VerticalOffset; view.Render(300); PresentationTests.Layout(root); root.UpdateLayout();
            Assert.Equal(before, PresentationTests.Tree(view).OfType<ScrollViewer>().First().VerticalOffset, 1);
            ((Border)root).Child = null;
        });
    }

    // ---- wording ----
    [Fact]
    public void GraphiteSelectionUsesAHighContrastOutline()
    {
        PresentationTests.Sta(() =>
        {
            var view = NewView(new FakeGuideHost { Detected = GuideFixture.Facts() });
            _ = GuideFixture.Laid(view);
            Theme.Apply("graphite");
            try
            {
                var root = PresentationTests.RenderRoot(view, view.Width + 22);
                PresentationTests.Layout(root);
                var selected = PresentationTests.Tree(root).OfType<Button>().First(b =>
                    AutomationProperties.GetHelpText(b) == Loc.Get("guide.apps.checked"));
                var outline = Assert.IsType<Border>(selected.Content);
                var brush = Assert.IsType<System.Windows.Media.SolidColorBrush>(outline.BorderBrush);
                Assert.True(outline.BorderThickness.Left >= 2);
                Assert.True(Theme.Contrast(brush.Color.ToString(), Theme.Current.GlassTop) >= 3);
            }
            finally { Theme.Apply("green"); }
        });
    }

    [Fact]
    public void InlinePlanStartsAtTheConversationTitle()
    {
        PresentationTests.Sta(() =>
        {
            var panel = FixtureEn.Panel();
            panel.Groups = GuideFixture.Single();
            var conversation = FixtureEn.Conversations[1];
            panel.State.Toggle(conversation.Key);
            panel.Render();
            var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
            PresentationTests.Layout(root);
            var texts = PresentationTests.Tree(root).OfType<TextBlock>().ToArray();
            var title = texts.First(t => t.Text == conversation.Title);
            var plan = texts.Single(t => t.Text == panel.Groups.Single(g => g.Key == conversation.Key).PlanSteps[0].Text);
            var titleX = title.TranslatePoint(new Point(), root).X;
            Assert.Equal(titleX, plan.TranslatePoint(new Point(), root).X, .5);
        });
    }

    [Fact]
    public void EnglishUsesUsageNotQuotaAndJoinedReasonsStartLowercase()
    {
        var json = File.ReadAllText(Path.Combine(Repo(), "src", "AiKeypad", "strings-en.json")); Assert.DoesNotContain("quota", json.Replace("\"quota.", "\"").Replace("\"claude.quota", "\""), StringComparison.OrdinalIgnoreCase);
        English(() =>
        {
            Assert.Equal("Show Claude usage", Loc.Get("claude.title")); Assert.Equal("Usage is running low", Loc.Get("quota.low")); Assert.Equal("Usage data is not available right now", Loc.Get("quota.unavailable"));
            Assert.Equal("Recognized", Loc.Get("guide.p.state.recognized"));
            Assert.Equal("Claude, waiting for you", Loc.Format("launcher.reasonJoin", "Claude", LauncherView.JoinedReason("Waiting for you")));
        });
        Assert.Equal("等你处理", LauncherView.JoinedReason("等你处理"));
    }

    // ---- rendered images, with the cut-off check ----
    internal static void NoCutOff(FrameworkElement view, string name, string skip = "")
    {
        var root = PresentationTests.RenderRoot(view, view.Width + 22); PresentationTests.Layout(root);
        foreach (var t in PresentationTests.Tree(root).OfType<TextBlock>().Where(t => t.Text.Length > 0 && t.ActualWidth > 0 && t.Text != skip))
        {
            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (t.TextWrapping == TextWrapping.NoWrap) Assert.True(t.DesiredSize.Width - t.Margin.Left - t.Margin.Right <= t.ActualWidth + .6, name + ": cut off \"" + t.Text + "\" (" + t.ActualWidth + " < " + t.DesiredSize.Width + ")");
        }
        ((Border)root).Child = null;
    }
    [Fact]
    public void EveryGuidePageRendersWithoutCutOffTextInBothLanguagesAndFourColors()
    {
        PresentationTests.Sta(() =>
        {
            foreach (var english in new[] { false, true })
            {
                Motion.Override = false;
                if (english) Loc.Choose(UiLanguage.English, "en-US");
                try
                {
                    var lang = english ? "en" : "zh"; var host = new FakeGuideHost { Current = new PanelSettings(Division: false) { GuideSeen = false }, Detected = GuideFixture.Facts(login: false), Startup = true };
                    var view = NewView(host);
                    foreach (var (name, page) in new[] { ("1-apps", GuidePage.Apps), ("2-place", GuidePage.Place), ("3-howto", GuidePage.HowTo), ("4-tips", GuidePage.Tips), ("5-division", GuidePage.Division), ("6-prompt", GuidePage.Prompt), ("7-about", GuidePage.About) })
                    {
                        view.Show(page == GuidePage.Prompt ? GuidePage.About : page); if (page == GuidePage.Prompt) GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Setup);
                        NoCutOff(view, lang + " " + name, view.PromptText); PresentationTests.Save(lang + "-" + name, view, "guide");
                    }
                    if (!english) foreach (var palette in Theme.Palettes)
                    { Theme.Apply(palette.Id); foreach (var page in new[] { GuidePage.Apps, GuidePage.Place, GuidePage.HowTo, GuidePage.Tips, GuidePage.Division }) { view.Show(page); NoCutOff(view, palette.Id + " " + page); } }
                }
                finally { Theme.Apply("green"); Loc.Choose(UiLanguage.Chinese, "zh-CN"); Motion.Override = null; }
            }
        });
    }
}

public sealed class ReleaseCheckTests
{
    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null && !File.Exists(Path.Combine(d.FullName, "build.ps1"))) d = d.Parent; return d!.FullName;
    }
    private static (int Code, string Output) Check(string folder)
    {
        var info = new System.Diagnostics.ProcessStartInfo("powershell", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(Repo(), "scripts", "release-check.ps1") + "\" -Path \"" + folder + "\"")
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var process = System.Diagnostics.Process.Start(info)!; var text = process.StandardOutput.ReadToEnd(); process.WaitForExit(); return (process.ExitCode, text);
    }
    [Fact]
    public void ReleaseCheckAcceptsThePublicDocsAndFailsOnEachKindOfPrivateContent()
    {
        using var files = new ServiceFiles();
        foreach (var name in new[] { "README.md", "README.zh-CN.md", "SOURCE.md" }) File.Copy(Path.Combine(Repo(), name), files.FilePath(name));
        var clean = Check(files.Root); Assert.True(clean.Code == 0, clean.Output);
        var bad = new Dictionary<string, string>
        {
            ["drive"] = "see " + "C" + ":\\Work\\notes.txt", ["mail"] = "write to someone" + "@" + "example.org", ["secret"] = "key = " + "sk-" + new string('a', 24),
            ["account"] = "https://github.com/" + "someone-else/repo", ["api"] = "https://api.github.com/" + "repos/someone-else/repo", ["user"] = "owner " + Environment.UserName
        };
        // The internal document names are in a local file that a clone of the public repository does not have (Release1CheckScriptTests covers that case).
        if (File.Exists(Path.Combine(Repo(), "scripts", "release-check.local.json"))) bad["internal"] = "from " + "task" + "-card-6d";
        foreach (var (name, line) in bad)
        {
            var path = files.FilePath(name + ".md"); File.WriteAllText(path, line + "\n");
            var result = Check(files.Root); Assert.True(result.Code != 0 && result.Output.Contains(name + ".md"), name + ": " + result.Output); File.Delete(path);
        }
    }
}
