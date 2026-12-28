using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AiKeypad.Tests;

// Stage 6c: one resource table, two languages.
[Collection("Presentation")]
public sealed class LanguageTableTests
{
    private static Dictionary<string, string> Table(string name)
    {
        var path = Path.Combine(RepoRoot(), "src", "AiKeypad", name);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
    }
    internal static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build.ps1"))) directory = directory.Parent;
        return directory!.FullName;
    }
    private static string[] Placeholders(string text) => Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Order().ToArray();

    [Fact]
    public void BothTablesHaveExactlyTheSameKeysAndPlaceholders()
    {
        var zh = Table("strings-zh.json"); var en = Table("strings-en.json");
        Assert.Empty(zh.Keys.Except(en.Keys)); Assert.Empty(en.Keys.Except(zh.Keys));
        foreach (var key in zh.Keys)
        {
            Assert.True(zh[key].Length > 0 && en[key].Length > 0, key);
            Assert.True(Placeholders(zh[key]).SequenceEqual(Placeholders(en[key])), "placeholders differ: " + key);
        }
    }

    [Fact]
    public void EnglishTableUsesStraightQuotesAndNoChinesePunctuation()
    {
        // The interface font draws curly quotes at full width, which leaves a gap in the middle of a word.
        var allowed = new[] { "tray.language", "tray.lang.zh" };
        foreach (var pair in Table("strings-en.json").Where(p => !allowed.Contains(p.Key)))
        {
            Assert.DoesNotMatch("[\u2018\u2019\u201C\u201D]", pair.Value);
            Assert.DoesNotMatch(@"[\u3000-\u303F\uFF00-\uFFEF\u4E00-\u9FFF]", pair.Value);
        }
    }

    [Fact]
    public void EnglishWordingIsShortAndSentenceCase()
    {
        var en = Table("strings-en.json");
        Assert.Equal("New chat", en["button.newChat"]); Assert.Equal("Allow once", en["action.approve"]);
        Assert.Equal("Allow for this chat", en["action.approveSession"]); Assert.Equal("Always allow", en["action.approveAlways"]); Assert.Equal("Deny", en["action.reject"]);
        Assert.Equal("What do you want to do today?", en["launcher.title"]); Assert.Equal("Projects", en["round.projects"]);
        Assert.Equal("Tasks and roles", en["work.title"]); Assert.Equal("Brief", en["work.brief"]); Assert.Equal("Detailed", en["work.detailed"]);
        Assert.Equal("Waiting for you", en["state.waiting"]); Assert.Equal("Running", en["conv.running"]); Assert.Equal("Done", en["conv.completed"]);
        Assert.Equal("Failed", en["conv.error"]); Assert.Equal("Idle", en["conv.idle"]);
        Assert.Contains("5-hour remaining", en["quota.details"]);
        foreach (var pair in en.Where(p => p.Value.Any(char.IsLetter)))
            Assert.False(pair.Value.Where(char.IsLetter).All(char.IsUpper) && pair.Value.Count(char.IsLetter) > 3, "all caps: " + pair.Key);
    }

    [Fact]
    public void EveryKeyUsedInSourceExistsInBothTables()
    {
        var zh = Table("strings-zh.json"); var en = Table("strings-en.json");
        var used = new HashSet<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "AiKeypad"), "*.cs").Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"Loc\.(Get|Format|Plural|Has)\(""([^""]+)""\s*[,)]"))
            {
                if (m.Groups[1].Value == "Plural") { used.Add(m.Groups[2].Value + ".one"); used.Add(m.Groups[2].Value + ".other"); }
                else used.Add(m.Groups[2].Value);
            }
        foreach (var key in used) { Assert.True(zh.ContainsKey(key), "zh missing " + key); Assert.True(en.ContainsKey(key), "en missing " + key); }
        // Keys built at run time: one per action, status, role, theme and refusal group.
        foreach (var action in Enum.GetValues<KeyAction>()) Assert.True(zh.ContainsKey("action." + action.JsonKey()), action.ToString());
        foreach (var id in new[] { "active", "waiting", "done", "failed", "aborted", "unconfirmed" }) Assert.True(en.ContainsKey("state." + id), id);
        foreach (var id in new[] { WorkStatus.RoleManager, WorkStatus.RoleImplementation, WorkStatus.RoleReview, WorkStatus.RoleEvaluation, WorkStatus.RoleDesign, WorkStatus.RoleResearch, WorkStatus.RoleOther }) Assert.True(en.ContainsKey("role." + id), id);
        foreach (var theme in Theme.Palettes) Assert.True(en.ContainsKey("theme." + theme.Id), theme.Id);
        using var apps = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "src", "AiKeypad", "apps.json")));
        foreach (var group in apps.RootElement.GetProperty("manualBlockedPrograms").EnumerateObject()) Assert.True(en.ContainsKey("refuse." + group.Name), group.Name);
    }

    [Fact]
    public void AMissingKeyFallsBackToTheChineseValueAndNeverShowsTheKey()
    {
        var zh = new Dictionary<string, string> { ["a"] = "中文", ["b"] = "仅中文" };
        var en = new Dictionary<string, string> { ["a"] = "English" };
        Assert.Equal("English", Loc.Lookup(en, zh, "a")); Assert.Equal("仅中文", Loc.Lookup(en, zh, "b"));
        Assert.Equal("", Loc.Lookup(en, zh, "nowhere")); Assert.Equal("", Loc.Get("no.such.key")); Assert.Equal("", Loc.Format("no.such.key", 1));
    }

    [Theory]
    [InlineData("zh-CN", true)] [InlineData("zh-TW", true)] [InlineData("zh-Hant-HK", true)] [InlineData("zh", true)]
    [InlineData("en-US", false)] [InlineData("en-GB", false)] [InlineData("ja-JP", false)] [InlineData("", false)]
    public void FollowSystemReadsTheDisplayLanguage(string culture, bool chinese) => Assert.Equal(chinese, Loc.ResolveChinese(UiLanguage.System, culture));

    [Theory]
    [InlineData(UiLanguage.Chinese, "en-US", true)] [InlineData(UiLanguage.English, "zh-CN", false)]
    public void APinnedLanguageIgnoresTheSystem(UiLanguage choice, string culture, bool chinese) => Assert.Equal(chinese, Loc.ResolveChinese(choice, culture));

    [Theory]
    [InlineData("zh", UiLanguage.Chinese)] [InlineData("en", UiLanguage.English)] [InlineData("system", UiLanguage.System)]
    [InlineData("", UiLanguage.System)] [InlineData("klingon", UiLanguage.System)] [InlineData(null, UiLanguage.System)]
    public void StoredNamesParseAndAnythingElseFollowsTheSystem(string? stored, UiLanguage expected) => Assert.Equal(expected, Loc.ParseStored(stored));

    [Fact]
    public void TheChoiceIsStoredInSettingsAndOtherFieldsSurvive()
    {
        using var f = new ServiceFiles(); var store = new SettingsStore(f.FilePath("settings.json"));
        File.WriteAllText(f.FilePath("settings.json"), "{\"future\":{\"x\":1}}");
        Assert.Equal("system", store.Load().Language);
        store.Save(store.Load() with { Language = "en" });
        Assert.Equal("en", store.Load().Language);
        Assert.Contains("\"future\"", File.ReadAllText(f.FilePath("settings.json")));
        File.WriteAllText(f.FilePath("settings.json"), "{\"language\":\"nonsense\"}"); Assert.Equal("system", store.Load().Language);
    }

    [Fact]
    public void StatusAndRoleIdentifiersCarryNoWording()
    {
        foreach (var field in typeof(WorkStatus).GetFields(BindingFlags.Static | BindingFlags.NonPublic).Where(f => f.IsLiteral))
            Assert.DoesNotMatch(@"[^\x00-\x7F]", (string)field.GetRawConstantValue()!);
        foreach (var id in new[] { WorkStatus.Active, WorkStatus.Waiting, WorkStatus.Done, WorkStatus.Failed, WorkStatus.Aborted, WorkStatus.Unconfirmed })
            Assert.NotEqual(id, WorkStatus.Label(id));
    }

    // Texts and key-name matching never depend on the interface language.
    [Fact]
    public async Task ButtonMatchingAndOutcomeIdsDoNotDependOnTheInterfaceLanguage()
    {
        var invoked = 0;
        var target = new Target(1, TargetApp.Claude);
        var buttons = new FakeButtons([new("Allow once", true, false, () => invoked++), new("允许一次", true, false, () => invoked += 10)]);
        var labels = Labels.Defaults();
        var ids = new List<string>(); var texts = new List<string>();
        foreach (var language in new[] { UiLanguage.Chinese, UiLanguage.English })
        {
            Loc.Choose(language, "ja-JP");
            try
            {
                Assert.Contains("Allow once", labels.For(TargetApp.Claude, KeyAction.Approve)); Assert.Contains("允许一次", labels.For(TargetApp.Claude, KeyAction.Approve));
                var one = new FakeButtons([new("允许一次", true, false, () => invoked++)]);
                var runner = new ActionRunner(new FakeForeground(target), new FakeInput(), one, labels, _ => { });
                var outcome = await runner.RunDetailedAsync(target, KeyAction.Approve);
                ids.Add(outcome!.Value.Id); texts.Add(outcome.Value.Text);
                Assert.True(outcome.Value.IsClicked);
            }
            finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); }
        }
        Assert.Equal(ids[0], ids[1]); Assert.Equal("clicked", ids[0]);
        Assert.Equal("已点击：批准一次", texts[0]); Assert.Equal("Clicked: Allow once", texts[1]);
        Assert.Equal(2, invoked);
        Assert.NotNull(buttons);
    }
    private sealed class FakeForeground(Target target) : IForeground { public Target Read() => target; }
    private sealed class FakeInput : IInput { public bool ModifiersHeld() => false; public bool Send(ushort key, bool up) => true; }
    private sealed class FakeButtons(IReadOnlyList<ButtonInfo> items) : IButtons
    {
        public IReadOnlyList<ButtonInfo> Query(nint window) => items;
        public Action? PrepareInvoke(ButtonInfo button) => button.Invoke;
    }

    [Fact]
    public void EnglishPluralsTellOneFromMany()
    {
        try
        {
            Loc.Choose(UiLanguage.English, "en-US");
            Assert.Equal("1 minute ago", Loc.Plural("time.minutesAgo", 1)); Assert.Equal("2 minutes ago", Loc.Plural("time.minutesAgo", 2));
            Assert.Equal("0 minutes ago", Loc.Plural("time.minutesAgo", 0)); Assert.Equal("1 hour ago", Loc.Plural("time.hoursAgo", 1));
            Assert.Equal("1 chat running", Loc.Plural("panel.runningCount", 1)); Assert.Equal("3 chats running", Loc.Plural("panel.runningCount", 3));
            var now = DateTimeOffset.Now;
            Assert.Equal("1 minute ago", PanelPresentation.Relative(now.AddMinutes(-1.5), now)); Assert.Equal("5 minutes ago", PanelPresentation.Relative(now.AddMinutes(-5), now));
            Assert.Equal("Just now", PanelPresentation.Relative(now.AddSeconds(-5), now));
            Loc.Choose(UiLanguage.Chinese, "en-US");
            Assert.Equal("1 分钟前", Loc.Plural("time.minutesAgo", 1)); Assert.Equal("2 分钟前", Loc.Plural("time.minutesAgo", 2));
        }
        finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); }
    }

    [Fact]
    public void ActionLogCarriesIdentifiersNotWording()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "src", "AiKeypad", "AppPaths.cs"));
        Assert.Contains("entry.Action.JsonKey()", text);
        Assert.DoesNotMatch(@"[\u4e00-\u9fff]", text);
    }
}

// Scans the shipped source for wording that skipped the resource table.
public sealed class HardCodedTextTests
{
    // (file, line pattern, reason). Every Chinese string left in src must match one entry; the counts are exact so a new one fails.
    private static readonly (string File, string Pattern, string Reason)[] Allowed =
    [
        ("WorkMonitorCollector.cs", @".", "diagnostic notices and evidence of the work monitor; kept in the debug dump, never drawn in a window"),
        ("WorkMonitorParsing.cs", @"路由就绪", "route evidence text for the debug dump"),
        ("DispatchEvidence.cs", @"任务\\s|任务卡|只执行docs", "data rules that recognise Chinese task-brief wording in transcripts"),
        ("WorkDivision.cs", @"你是", "data rule that skips the opening of a worker prompt"),
        ("Recommender.cs", @"LongProjectTerms", "keywords matched against what the user types; both languages stay matched"),
        ("NewProjectPlanner.cs", @"\{ ""我想""", "words stripped from what the user types before it becomes a folder name"),
        ("Labels.cs", @"ContainsAny", "button-name matching data; both languages always match"),
        ("Measurement.cs", @"work\.路由", "name of a measurement counter, never displayed"),
        ("LocalSqlite.cs", @"throw new", "exception text is caught inside the program and never displayed"),
        ("MicroStartupRegistration.cs", @"throw new", "exception text is caught inside the program and never displayed"),
        ("StartupOptions.cs", @"throw new", "argument exception text is never displayed"),
        ("WindowsServices.cs", @"throw new", "internal exception text is never displayed"),
        ("OpenActions.cs", @"throw new", "argument exception text is never displayed"),
        ("Conversations.cs", @"throw new", "exception text is caught inside the program and never displayed"),
        ("App.xaml.cs", @"目标：|当前前台|重新诊断|可用=", "text of the --probe diagnostic file, a developer tool"),
        ("TraceFolds.cs", @"//", "a code comment"),
    ];
    private static string Strip(string line) => Regex.Replace(line, @"^\s*///?.*$", "");

    [Fact]
    public void NoChineseInterfaceTextOutsideTheAllowList()
    {
        var src = Path.Combine(LanguageTableTests.RepoRoot(), "src", "AiKeypad");
        var offenders = new List<string>(); var used = new HashSet<int>();
        foreach (var file in Directory.GetFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".cs") || f.EndsWith(".xaml")) && !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]")))
        {
            var name = Path.GetFileName(file); var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!Regex.IsMatch(lines[i], @"[\u4e00-\u9fff]")) continue;
                var index = Array.FindIndex(Allowed, a => a.File == name && Regex.IsMatch(lines[i], a.Pattern));
                if (index >= 0) used.Add(index); else offenders.Add(name + ":" + (i + 1) + "  " + lines[i].Trim());
            }
        }
        Assert.True(offenders.Count == 0, "Chinese text outside the resource tables:\n" + string.Join("\n", offenders));
        for (var i = 0; i < Allowed.Length; i++) Assert.True(used.Contains(i), "unused allow-list entry (remove it): " + Allowed[i].File + " " + Allowed[i].Pattern);
        Assert.All(Allowed, a => Assert.True(a.Reason.Length > 10));
    }

    [Fact]
    public void NoEnglishInterfaceTextIsWrittenInTheCode()
    {
        var src = Path.Combine(LanguageTableTests.RepoRoot(), "src", "AiKeypad");
        // Text-bearing calls whose literal argument would be wording; icon names and empty strings carry no letters of their own.
        var calls = new[]
        {
            @"SoftUi\.(Text|Title|RightText|Button)\(\s*\$?""[^""]*[A-Za-z]{2}", @"SoftUi\.Round\(\s*""[a-z]+"",\s*\$?""", @"ToolStripMenuItem\(\s*\$?""[^""]*[A-Za-z]{2}",
            @"MessageBox\.Show\([^;]*?""[^""]*[A-Za-z]{3}", @"SetName\([^,]+,\s*\$?""[^""]*[A-Za-z]{2}", @"ToolTip\s*=\s*\$?""[^""]*[A-Za-z]{2}", @"\bTitle\s*=\s*\$?""[^""]*[A-Za-z]{2}",
            @"SetStatus\(\s*\$?""[^""]*[A-Za-z]{2}", @"\bText\s*=\s*\$?""[^""]*[A-Za-z]{2}", @"new Run\(\s*\$?""[^""]*[A-Za-z]{2}", @"Notice\s*=\s*\$?""[^""]*[A-Za-z]{2}"
        };
        var offenders = new List<string>();
        foreach (var file in Directory.GetFiles(src, "*.cs").Concat(Directory.GetFiles(src, "*.xaml")))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                // Keys passed to Loc and the holes of interpolated strings are not wording.
                var code = Regex.Replace(Regex.Replace(lines[i], @"Loc\.\w+\(""[^""]*""", "Loc.X("), @"\{[^}]*\}", "{}");
                if (!Strip(lines[i]).StartsWith("//") && calls.Any(c => Regex.IsMatch(code, c))) offenders.Add(Path.GetFileName(file) + ":" + (i + 1) + "  " + lines[i].Trim());
            }
        }
        foreach (var xaml in Directory.GetFiles(src, "*.xaml"))
            foreach (Match m in Regex.Matches(File.ReadAllText(xaml), @"\b(Title|Text|Content|ToolTip|AutomationProperties\.Name)=""([^""{]*)"""))
                if (m.Groups[2].Value.Any(char.IsLetter)) offenders.Add(Path.GetFileName(xaml) + "  " + m.Value);
        Assert.True(offenders.Count == 0, "wording written in code:\n" + string.Join("\n", offenders));
    }
}

[Collection("Presentation")]
public sealed class LanguageWindowTests
{
    private static IEnumerable<string> Texts(DependencyObject root)
    {
        foreach (var node in PresentationTests.Tree(root))
        {
            if (node is TextBlock t && t.Text.Length > 0) yield return t.Text;
            if (node is FrameworkElement e && e.ToolTip is string tip && tip.Length > 0) yield return tip;
            if (AutomationProperties.GetName(node) is { Length: > 0 } name) yield return name;
        }
    }
    private static void Layout(FrameworkElement view, double width)
    { var root = PresentationTests.RenderRoot(view, width); PresentationTests.Layout(root); ((Border)root).Child = null; }
    private static bool Chinese(string text) => Regex.IsMatch(text, @"[\u4e00-\u9fff]");

    [Fact]
    public void SwitchingTheLanguageRewritesAllTextAndKeepsDraftsSelectionAndExpansion()
    {
        PresentationTests.Sta(() =>
        {
            Motion.Override = false;
            try
            {
                Loc.Choose(UiLanguage.Chinese, "zh-CN");
                var panel = FixtureEn.Panel(); panel.State.Toggle(FixtureEn.Conversations[1].Key); panel.Render();
                var waiting = FixtureEn.Panel(); waiting.Target = new(1, TargetApp.Codex); waiting.State.Toggle(FixtureEn.Conversations[0].Key); waiting.Render();
                var work = new WorkView { Detail = true, Groups = FixtureEn.Groups, SelectedKey = "Codex:web" }; work.Render();
                var launcher = new LauncherView { Quotas = FixtureEn.Quotas, Results = FixtureEn.Recommendations }; launcher.State.Selection = 1; launcher.Input.Text = "my draft 记账";
                launcher.NameBox.Text = "typed name"; launcher.Render();
                var before = new FrameworkElement[] { panel, waiting, work, launcher }.SelectMany(v => { Layout(v, v.Width + 22); return Texts(v); }).ToArray();
                Assert.Contains(before, Chinese);
                Loc.Choose(UiLanguage.English, "en-US");
                launcher.ApplyLanguage(); panel.Render(); waiting.Render(); work.Render(); launcher.Render();
                foreach (var view in new FrameworkElement[] { panel, waiting, work, launcher })
                {
                    Layout(view, view.Width + 22);
                    Assert.DoesNotContain(Texts(view), Chinese);
                }
                Assert.Equal(FixtureEn.Conversations[1].Key, panel.State.Expanded); Assert.Equal(FixtureEn.Conversations[0].Key, waiting.State.Expanded);
                Assert.Equal("Codex:web", work.SelectedKey); Assert.True(work.Detail);
                Assert.Equal("my draft 记账", launcher.Input.Text); Assert.Equal("typed name", launcher.NameBox.Text); Assert.Equal(1, launcher.State.Selection);
                var texts = Texts(waiting).ToArray();
                Assert.DoesNotContain("Allow once", texts); Assert.DoesNotContain("Deny", texts); Assert.Contains("Needs approval", texts);
                Assert.Contains(texts, t => t.Contains("Needs approval"));
                Assert.Contains(Texts(work), t => t == "Waiting for you");
                Loc.Choose(UiLanguage.Chinese, "zh-CN");
                panel.Render(); Layout(panel, panel.Width + 22);
                Assert.Contains(Texts(panel), t => t.Contains("运行中")); Assert.DoesNotContain(Texts(panel), t => t.Contains("Running"));
            }
            finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); Motion.Override = null; }
        });
    }

    [Fact]
    public void EnglishWindowsDoNotCutOffTextAndNewChatKeepsEightPixelsOfAir()
    {
        PresentationTests.Sta(() =>
        {
            Motion.Override = false;
            try
            {
                Loc.Choose(UiLanguage.English, "en-US");
                var mine = new HashSet<string>(FixtureEn.Conversations.Select(c => c.Title).Concat(FixtureEn.Groups.SelectMany(g => new[] { g.Title, g.ManagerWhat }.Concat(g.Assignments.Select(a => a.What)).Concat(g.PlanSteps.Select(s => s.Text))))
                    .Concat(FixtureEn.LongGroups.SelectMany(g => new[] { g.Title }.Concat(g.Assignments.Select(a => a.What)).Concat(g.PlanSteps.Select(s => s.Text)))).Concat(FixtureEn.Projects.Select(p => p.Name))
                    .Concat(FixtureEn.Recommendations.Select(r => r.Title)).Append("Keypad lag check"));
                var views = new List<(string Name, FrameworkElement View, double Width)>();
                var normal = FixtureEn.Panel(); views.Add(("panel", normal, PanelView.ShellWidth));
                var open = FixtureEn.Panel(); open.State.Toggle(FixtureEn.Conversations[1].Key); views.Add(("panel-open", open, PanelView.ShellWidth));
                var approve = FixtureEn.Panel(); approve.Target = new(1, TargetApp.Codex); approve.State.Toggle(FixtureEn.Conversations[0].Key); views.Add(("panel-approve", approve, PanelView.ShellWidth));
                var collapsed = FixtureEn.Panel(); collapsed.State.Collapsed = true; views.Add(("panel-collapsed", collapsed, PanelView.ShellWidth));
                var projects = FixtureEn.Panel(); projects.State.ToggleProjects(); projects.State.ToggleProject(FixtureEn.Projects[0].Key); views.Add(("panel-projects", projects, PanelView.ShellWidth));
                var empty = FixtureEn.Panel(); empty.Conversations = []; empty.Target = default; empty.Quotas = new([new(TargetApp.Claude, 62, 38, null, null, DateTimeOffset.Now.AddMinutes(-47), true, 47), new(TargetApp.Codex, null, null, null, null, null, true, null)], null); views.Add(("panel-empty", empty, PanelView.ShellWidth));
                var unadapted = FixtureEn.Panel(); unadapted.Target = new(1, new TargetApp("vscode")); views.Add(("panel-unadapted", unadapted, PanelView.ShellWidth));
                var brief = new WorkView { Groups = FixtureEn.Groups }; views.Add(("work-brief", brief, 452));
                var detail = new WorkView { Detail = true, Groups = FixtureEn.Groups, SelectedKey = FixtureEn.Conversations[1].Key }; views.Add(("work-detail", detail, WorkView.DetailWidth + 22));
                var launcher = new LauncherView { Quotas = FixtureEn.Quotas, Results = FixtureEn.Recommendations }; views.Add(("launcher", launcher, 620));
                var stale = new LauncherView { Quotas = new([new(TargetApp.Claude, 62, 38, null, null, DateTimeOffset.Now.AddMinutes(-47), true, 47), new(TargetApp.Codex, 8, 54, null, null, DateTimeOffset.Now, false, 0)], null), Results = FixtureEn.Recommendations }; views.Add(("launcher-stale", stale, 620));
                foreach (var (name, view, _) in views)
                {
                    if (view is PanelView p) p.Render(); if (view is WorkView w) w.Render(); if (view is LauncherView l) l.Render();
                    var root = PresentationTests.RenderRoot(view, view.Width + 22); PresentationTests.Layout(root);
                    foreach (var t in PresentationTests.Tree(root).OfType<TextBlock>().Where(t => t.Text.Length > 0 && !mine.Contains(t.Text) && t.IsVisible || t.Text.Length > 0 && !mine.Contains(t.Text) && t.ActualWidth > 0))
                    {
                        t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Assert.True(t.DesiredSize.Width - t.Margin.Left - t.Margin.Right <= t.ActualWidth + .6, name + ": cut off \"" + t.Text + "\" (" + t.ActualWidth + " < " + t.DesiredSize.Width + ")");
                    }
                    if (view is PanelView panel)
                    {
                        var chat = Answer3Tests.NewChatButton(panel);
                        var content = (FrameworkElement)chat.Content;
                        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Assert.True(content.DesiredSize.Width + 16 <= chat.ActualWidth + .1, name);
                    }
                    ((Border)root).Child = null;
                }
            }
            finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); Motion.Override = null; }
        });
    }

    [Fact]
    public void RenderTheEnglishSetForReview()
    {
        PresentationTests.Sta(() =>
        {
            Motion.Override = false;
            try
            {
                Loc.Choose(UiLanguage.English, "en-US");
                void Save(string name, FrameworkElement view) => PresentationTests.Save(name, view, "en");
                foreach (var palette in Theme.Palettes) { Theme.Apply(palette.Id); Save("panel-normal" + (palette.Id == "green" ? "" : "-" + palette.Id), FixtureEn.Panel()); }
                Theme.Apply("green");
                var division = FixtureEn.Panel(); division.State.Toggle(FixtureEn.Conversations[1].Key); Save("panel-division", division);
                var approve = FixtureEn.Panel(); approve.Target = new(1, TargetApp.Codex); approve.State.Toggle(FixtureEn.Conversations[0].Key); Save("panel-approve", approve);
                var collapsed = FixtureEn.Panel(); collapsed.State.Collapsed = true; Save("panel-collapsed", collapsed);
                var quiet = FixtureEn.Panel(); quiet.State.Collapsed = true; quiet.Conversations = FixtureEn.Conversations.Where(c => c.Status == ConversationStatus.Running).ToImmutableArray(); Save("panel-collapsed-quiet", quiet);
                var empty = FixtureEn.Panel(); empty.Conversations = []; empty.Target = default; empty.Quotas = new([new(TargetApp.Claude, 62, 38, null, null, DateTimeOffset.Now.AddMinutes(-47), true, 47), new(TargetApp.Codex, null, null, null, null, null, true, null)], null); Save("panel-empty", empty);
                var projects = FixtureEn.Panel(); projects.State.ToggleProjects(); Save("panel-projects", projects); projects.State.ToggleProject(FixtureEn.Projects[0].Key); Save("panel-project-open", projects);
                var unadapted = FixtureEn.Panel(); unadapted.Target = new(1, new TargetApp("vscode")); Save("panel-unadapted", unadapted);
                var brief = new WorkView { Groups = FixtureEn.Groups }; brief.Render(); Save("work-brief", brief);
                var detail = new WorkView { Detail = true, Groups = FixtureEn.Groups, SelectedKey = FixtureEn.Conversations[1].Key }; detail.Render(); Save("work-detail", detail);
                var longWork = new WorkView { Detail = true, Groups = FixtureEn.LongGroups }; longWork.Render(); Save("work-detail-long", longWork);
                var launcher = new LauncherView { Quotas = FixtureEn.Quotas, Results = FixtureEn.Recommendations }; launcher.Render(); Save("launcher-empty", launcher);
                var stale = new LauncherView { Quotas = new([new(TargetApp.Claude, 62, 38, null, null, DateTimeOffset.Now.AddMinutes(-47), true, 47), new(TargetApp.Codex, 8, 54, null, null, DateTimeOffset.Now, false, 0)], null), Results = FixtureEn.Recommendations }; stale.Render(); Save("launcher-stale-quota", stale);
                launcher.NewProject = true; launcher.Input.Text = "I want a big budget app project"; launcher.NameBox.Text = "Budget app"; launcher.FolderBox.Text = @"C:\Example\Projects\Budget app";
                launcher.Results = [new(RecommendationKind.NewProject, TargetApp.Nimbalyst, Loc.Format("rec.newProjectTitle", "Nimbalyst", "Budget app"), Loc.Get("launcher.newProjectReason"), 1)]; launcher.Render(); Save("launcher-new-project", launcher);
            }
            finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); Theme.Apply("green"); Motion.Override = null; }
        });
    }
}
