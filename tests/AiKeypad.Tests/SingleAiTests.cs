using System.Collections.Immutable;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using AiKeypad;

namespace AiKeypad.Tests;

// The first-run tutorial (four pages), the choice of AI apps, the big-task choice, the desktop and taskbar icons.
// Nothing here touches the real desktop, registry or settings: shortcuts go to a temporary folder, settings to fakes.
[Collection("Presentation")]
public sealed class SingleAiTests
{
    private static GuideView NewView(FakeGuideHost host) => new(host, new GuideLinks("", ""), "1.0.0", "Windows 11");
    private static void English(Action action) { Loc.Choose(UiLanguage.English, "en-US"); try { action(); } finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); } }
    private static void Both(Action<bool> action) { action(false); English(() => action(true)); }
    private static ImmutableHashSet<TargetApp> Set(params TargetApp[] apps) => apps.ToImmutableHashSet();
    private static readonly TargetApp C = TargetApp.Claude, X = TargetApp.Codex, N = TargetApp.Nimbalyst;
    private static FakeGuideHost Host(bool seen = false, params TargetApp[] installed) => new()
    {
        Current = new PanelSettings(Division: false) { GuideSeen = seen },
        Detected = new([.. installed.Select(id => new GuideApp(GuideFixture.App(id), AppReadiness.Ready, true, true, id == X ? UsageState.Working : id == C ? UsageState.Off : UsageState.None))])
    };
    private static Button[] Cards(GuideView view) => GuideFixture.Laid(view).OfType<Button>().Where(b => AutomationProperties.GetName(b).Contains(", ")).ToArray();

    // ---- use ----
    [Theory]
    [InlineData(false, false, false, "Ask")]
    [InlineData(true, false, false, "Claude")]
    [InlineData(false, true, false, "Codex")]
    [InlineData(false, false, true, "Ask")]
    [InlineData(true, true, false, "Both")]
    [InlineData(true, false, true, "Claude")]
    [InlineData(false, true, true, "Codex")]
    [InlineData(true, true, true, "Both")]
    public void TheUseValueFollowsAllEightCombinations(bool claude, bool codex, bool nim, string expected)
    {
        var chosen = new List<TargetApp>(); if (claude) chosen.Add(C); if (codex) chosen.Add(X); if (nim) chosen.Add(N);
        Assert.Equal(Enum.Parse<GuideUse>(expected), AppChoice.Use(chosen));
    }

    // ---- saving the choice ----
    [Fact]
    public void TheChoiceWritesOnlyTheThreeAppsAndKeepsAddedAppsAndOtherSettings()
    {
        var before = new PanelSettings(Division: true, Theme: "pink") { ManualAppPaths = ["tool-fixture.exe"], AppVisibility = ImmutableDictionary<string, bool>.Empty.Add("manual-fixture", false).Add("cursor", true) };
        var after = AppChoice.Apply(before, [X]);
        Assert.False(after.AppVisibility["claude"]); Assert.True(after.AppVisibility["codex"]); Assert.False(after.AppVisibility["nimbalyst"]);
        Assert.False(after.AppVisibility["manual-fixture"]); Assert.True(after.AppVisibility["cursor"]);
        Assert.Equal(before.ManualAppPaths, after.ManualAppPaths); Assert.Equal("pink", after.Theme); Assert.True(after.Division);
    }
    [Fact]
    public void ThePreselectionIsWhatWasFoundThenWhatIsSaved()
    {
        var found = new[] { GuideFixture.App(C), GuideFixture.App(N) };
        Assert.Equal(Set(C, N), AppChoice.Initial(new PanelSettings(), found));
        Assert.Empty(AppChoice.Initial(new PanelSettings(), []));
        var saved = AppChoice.Apply(new PanelSettings(), [X]);
        Assert.Equal(Set(X), AppChoice.Initial(saved, found));
    }
    [Fact]
    public void NothingIsSavedUntilContinueAndEscapeClosesWithoutChangingAnything()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(false, C, X, N); var view = NewView(host); var visibilityBefore = host.Current.AppVisibility;
            Cards(view).First(b => AutomationProperties.GetName(b).StartsWith("Codex")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.DoesNotContain(host.Calls, c => c.StartsWith("apps:")); Assert.Same(visibilityBefore, host.Current.AppVisibility);
            var closed = false; view.Finished = () => closed = true; view.HandleKey(Key.Escape); Assert.True(closed);
            Assert.DoesNotContain(host.Calls, c => c.StartsWith("apps:") || c.StartsWith("place:")); Assert.Equal(visibilityBefore, host.Current.AppVisibility);
        });
    }
    [Fact]
    public void ContinueSavesTheChosenAppsAndAtLeastOneMustBeChosen()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(false, C, X, N); var view = NewView(host);
            GuideFixture.Invoke(view, "Toggle", C); GuideFixture.Invoke(view, "Toggle", N);
            view.HandleKey(Key.Enter); Assert.Contains("apps:codex", host.Calls); Assert.Equal(GuidePage.Place, view.Page);
            Assert.False(host.Current.AppVisibility["claude"]); Assert.True(host.Current.AppVisibility["codex"]);
            var none = Host(false, C); var again = NewView(none); GuideFixture.Invoke(again, "Toggle", C);
            Assert.False(GuideFixture.Laid(again).OfType<Button>().Single(b => AutomationProperties.GetName(b) == Loc.Get("guide.btn.continue")).IsEnabled);
            again.HandleKey(Key.Enter); Assert.Equal(GuidePage.Apps, again.Page); Assert.DoesNotContain(none.Calls, c => c.StartsWith("apps:"));
            Assert.Contains(Loc.Get("guide.apps.nimbalyst.optionalNote"), GuideFixture.Texts(again));
        });
    }
    [Fact]
    public void ApplicationsPageStatesTheChoiceAndSaysWhenNothingWasFound()
    {
        PresentationTests.Sta(() => Both(english =>
        {
            var one = Host(false, X); var view = NewView(one); var text = GuideFixture.Texts(view);
            Assert.Contains(Loc.Get("guide.apps.nimbalyst.optionalNote"), text); Assert.Contains(Loc.Get("guide.apps.found"), text); Assert.Contains(Loc.Get("guide.apps.missing"), text);
            var all = NewView(Host(false, C, X, N));
            Assert.Contains(Loc.Get("guide.apps.many"), GuideFixture.Texts(all));
            GuideFixture.Invoke(all, "Toggle", N); GuideFixture.Invoke(all, "Toggle", C);
            Assert.Contains(Loc.Format("guide.apps.one", "Codex"), GuideFixture.Texts(all));
            var empty = NewView(Host(false)); var emptyText = GuideFixture.Texts(empty);
            Assert.Contains(Loc.Get("guide.apps.install"), emptyText); Assert.Contains(Loc.Get("guide.btn.recheck"), emptyText);
        }));
    }
    [Fact]
    public void NimbalystAppCardOffersAnIndependentInstallLinkAndRechecksDetection() =>
        PresentationTests.Sta(() => Both(english =>
        {
            const string url = "https://nimbalyst.com/";
            var host = Host(false, C, X);
            var view = NewView(host);
            var tree = GuideFixture.Laid(view);
            var card = Assert.Single(Cards(view), b => AutomationProperties.GetName(b).StartsWith("Nimbalyst, ", StringComparison.Ordinal));
            Assert.Equal(Loc.Get("guide.apps.unchecked"), AutomationProperties.GetItemStatus(card));
            var description = english ? "Optional. Use Claude and Codex together in one project." : "可选。把 Claude 和 Codex 放在同一个项目里用。";
            Assert.Equal("Nimbalyst, " + description, AutomationProperties.GetName(card));
            Assert.DoesNotContain(Loc.Get("guide.apps.missing"), GuideFixture.Texts(view));
            Assert.Contains(english ? "Everything works without Nimbalyst." : "不装 Nimbalyst 也能正常用。", GuideFixture.Texts(view));
            var link = Assert.Single(tree.OfType<Button>(), b => AutomationProperties.GetName(b) == (english ? "Get it" : "去官网"));
            Assert.True(link.Focusable && link.IsTabStop && card.Focusable);
            Assert.True(tree.IndexOf(card) < tree.IndexOf(link));
            Assert.False(link.IsDescendantOf(card));
            Assert.Empty(host.Links);
            Assert.True(view.HandleKey(Key.Enter, link));
            Assert.Equal([url], host.Links);
            Assert.Equal(Loc.Get("guide.apps.unchecked"), AutomationProperties.GetItemStatus(card));
            Assert.True(view.HandleKey(Key.Space, card));
            Assert.True(view.HandleKey(Key.Space, Cards(view)[2]));
            var recheck = Assert.Single(GuideFixture.Laid(view).OfType<Button>(), b => AutomationProperties.GetName(b) == Loc.Get("guide.btn.recheck"));
            recheck.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(["recheck"], host.Calls);
            host.Detected = Host(false, C, X, N).Detected;
            view.Refresh();
            Assert.Equal(3, GuideFixture.Laid(view).OfType<TextBlock>().Count(t => t.Text == Loc.Get("guide.apps.found")));
            Assert.DoesNotContain(GuideFixture.Laid(view).OfType<Button>(), b => AutomationProperties.GetName(b) == AutomationProperties.GetName(link));
            Assert.Equal(Loc.Get("guide.apps.unchecked"), AutomationProperties.GetItemStatus(Cards(view)[2]));
            Assert.Equal([url], host.Links);

            var missing = Host(false, X);
            var next = NewView(missing);
            Assert.True(next.HandleKey(Key.Enter));
            Assert.Equal(GuidePage.Place, next.Page);
            Assert.Equal(["apps:codex"], missing.Calls);
        }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstalledNimbalystKeepsItsOriginalCardAndSummary(bool all) =>
        PresentationTests.Sta(() => Both(english =>
        {
            var host = all ? Host(false, C, X, N) : Host(false, N);
            var view = NewView(host);
            var tree = GuideFixture.Laid(view);
            Assert.Equal(all ? 3 : 1, tree.OfType<TextBlock>().Count(t => t.Text == Loc.Get("guide.apps.found")));
            Assert.Equal(all ? 0 : 2, tree.OfType<TextBlock>().Count(t => t.Text == Loc.Get("guide.apps.missing")));
            var card = Cards(view)[2];
            Assert.Equal("Nimbalyst, " + Loc.Get("guide.apps.nimbalyst.desc"), AutomationProperties.GetName(card));
            Assert.Equal(Loc.Get("guide.apps.checked"), AutomationProperties.GetItemStatus(card));
            Assert.Contains(all ? Loc.Get("guide.apps.many") : Loc.Format("guide.apps.one", "Nimbalyst"), GuideFixture.Texts(view));
            Assert.DoesNotContain(tree.OfType<Button>(), b => AutomationProperties.GetName(b) is "Get it" or "去官网" ||
                AutomationProperties.GetName(b) == Loc.Get("guide.btn.recheck"));
            Assert.Empty(host.Links);
        }));

    [Fact]
    public void TheNimbalystInstallLinkRequiresAnExactWhitelistMatch()
    {
        const string url = "https://nimbalyst.com/";
        Assert.True(PublicLinks.IsAllowed(url));
        Assert.True(OpenLinks.IsAllowed(url));
        foreach (var other in new[] { url.TrimEnd('/'), url + "?source=guide", url + "#download", "https://Nimbalyst.com/", "https://nimbalyst.com.example/" })
        {
            Assert.False(PublicLinks.IsAllowed(other));
            Assert.False(OpenLinks.IsAllowed(other));
        }
    }
    [Fact]
    public void CardsAreReachableByKeyboardAndReadTheirCheckedState()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(false, C, X); var view = NewView(host);
            var cards = Cards(view); Assert.Equal(3, cards.Length);
            Assert.All(cards, b => Assert.True(b.Focusable));
            Assert.Equal(Loc.Get("guide.apps.checked"), AutomationProperties.GetHelpText(cards[0])); Assert.Equal(Loc.Get("guide.apps.unchecked"), AutomationProperties.GetHelpText(cards[2]));
            Assert.True(view.HandleKey(Key.Space, cards[2]));
            Assert.Equal(Loc.Get("guide.apps.checked"), AutomationProperties.GetHelpText(Cards(view)[2]));
            Assert.False(view.HandleKey(Key.Space));
        });
    }
    [Fact]
    public void AnUpgradedUserIsNotShownTheTutorialAndKeepsTheirVisibility()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("settings.json");
        File.WriteAllText(path, "{\"appVisibility\":{\"claude\":false}}");
        var settings = new SettingsStore(path).Load();
        Assert.False(GuideFlow.ShowAtStartup(settings)); Assert.False(settings.AppVisibility["claude"]); Assert.True(settings.TaskbarIcon); Assert.Equal(DivisionStartMode.Ask, settings.DivisionStart);
    }

    // ---- only the chosen apps appear ----
    [Fact]
    public void OnlyCodexLeavesNothingOfTheOtherTwoInListsKeysEntriesAndWork()
    {
        var all = AppCatalog.BuiltIns.Where(a => AppChoice.Choices.Contains(a.Id)).ToArray();
        var availability = new AppAvailability(); availability.ApplyDetected(all, AppChoice.Apply(new PanelSettings(), [X]));
        Assert.Equal([X], availability.Visible.Select(a => a.Id).ToArray());
        foreach (var other in new[] { C, N }) foreach (var capability in new[] { AppCapability.Conversations, AppCapability.Quota, AppCapability.Projects, AppCapability.OpenLinks, AppCapability.Direct, AppCapability.Dispatch })
            Assert.False(availability.Has(other, capability), other + " " + capability);
        Assert.True(availability.Has(X, AppCapability.Dispatch));
        Assert.Null(AppDetector.Windows.Identify(availability.Visible, "Fixture/WindowsApps/Claude_1/app/Claude.exe"));
        var facts = GuideFacts.Build(availability.Visible, new ConversationSnapshot([], [], []), new QuotaSnapshot([], null), true, false);
        Assert.Equal([X], facts.Apps.Select(a => a.App.Id).ToArray());
        availability.ApplyDetected(all, AppChoice.Apply(new PanelSettings(), [X, C]));
        Assert.Equal(2, availability.Visible.Count);
    }
    [Fact]
    public void AnAppThatIsChosenButNotInstalledAppearsOnceItIsInstalled()
    {
        var availability = new AppAvailability(); var settings = AppChoice.Apply(new PanelSettings(), [X, C]);
        availability.ApplyDetected([GuideFixture.App(X)], settings); Assert.Single(availability.Visible);
        availability.ApplyDetected([GuideFixture.App(X), GuideFixture.App(C)], settings); Assert.Equal(2, availability.Visible.Count);
        availability.ApplyDetected([GuideFixture.App(X), GuideFixture.App(C), GuideFixture.App(N)], settings); Assert.Equal(2, availability.Visible.Count);
    }
    [Fact]
    public void WithOneUsageAppTheUsageAreaIsOneColumnAcrossTheFullWidthAndTheLauncherAsksOnlyThatApp()
    {
        PresentationTests.Sta(() =>
        {
            var panel = new PanelView { Apps = [GuideFixture.App(X)], Quotas = new([new(X, 86, 54, null, null, DateTimeOffset.Now, false, 0)], null), Conversations = [], Recent = [] }; panel.Render();
            var grid = GuideFixture.Laid(panel).OfType<Grid>().First(g => g.Margin == new Thickness(16, 13, 16, 11));
            Assert.Single(grid.ColumnDefinitions); Assert.True(grid.ActualWidth > 300);
            Assert.DoesNotContain("Claude", GuideFixture.Texts(panel));
            var launcher = new LauncherView { Apps = [GuideFixture.App(X)] }; launcher.RenderQuotas();
            var text = GuideFixture.Texts(launcher); Assert.Contains("Codex", text); Assert.DoesNotContain("Claude", text); Assert.DoesNotContain("Nimbalyst", text);
        });
    }

    // ---- page two ----
    [Fact]
    public void NothingIsAppliedBeforeNextAndFirstRunOffersBothIconsOn()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(false, C, X, N); var view = NewView(host); view.Show(GuidePage.Place);
            Assert.DoesNotContain(host.Calls, c => c.StartsWith("place:")); view.HandleKey(Key.Enter);
            Assert.Contains("place:True,True", host.Calls); Assert.Equal(GuidePage.HowTo, view.Page);
        });
    }
    [Fact]
    public void ReopeningShowsTheRealStateAndTurningAnIconOffAppliesOnlyOnNext()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(true, C, X); host.Current = host.Current with { TaskbarIcon = false }; var view = NewView(host); view.Show(GuidePage.Place);
            var names = new[] { "guide.place.desktop", "guide.place.taskbar", "guide.place.startup" }.Select(Loc.Get).ToArray();
            var switches = GuideFixture.Laid(view).OfType<Button>().Where(b => names.Contains(AutomationProperties.GetName(b))).ToArray();
            Assert.Equal(3, switches.Length); Assert.All(switches, b => Assert.NotEmpty(AutomationProperties.GetHelpText(b)));
            view.HandleKey(Key.Enter); Assert.Contains("place:-,False", host.Calls);
        });
    }
    [Fact]
    public void ThePlacePageMentionsAClaudeUsageRowOnlyWhenClaudeIsKeptAndItsUsageIsOff()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(false, C, X); var view = NewView(host); view.Show(GuidePage.Place);
            Assert.Contains(Loc.Format("guide.usage.title", "Claude"), GuideFixture.Texts(view));
            GuideFixture.Invoke(view, "Toggle", C); Assert.DoesNotContain(Loc.Format("guide.usage.title", "Claude"), GuideFixture.Texts(view));
            host.Detected = GuideFixture.Facts(claudeUsage: true); view.Show(GuidePage.Apps); view.Show(GuidePage.Place); Assert.DoesNotContain(Loc.Format("guide.usage.title", "Claude"), GuideFixture.Texts(view));
            host.Detected = GuideFixture.Facts(login: false); view.Show(GuidePage.Apps); view.Show(GuidePage.Place); Assert.Contains(Loc.Format("guide.sub.login", "Codex"), GuideFixture.Texts(view));
        });
    }

    // ---- prompts ----
    [Fact]
    public void TheInstallPromptSetsUseAndStartInOneStepForEachCase()
    {
        var expectedZh = new Dictionary<GuideUse, string>
        {
            [GuideUse.Claude] = "我只用 Claude。把它的 config.json 里的 use 设成 \"claude\"（没有这一行就加上），start 设成 \"ask\"，只改这两项。",
            [GuideUse.Codex] = "我只用 Codex。把它的 config.json 里的 use 设成 \"codex\"（没有这一行就加上），start 设成 \"ask\"，只改这两项。",
            [GuideUse.Both] = "我 Claude 和 Codex 都用。把它的 config.json 里的 use 设成 \"both\"（没有这一行就加上），start 设成 \"ask\"，只改这两项。",
            [GuideUse.Ask] = "先问我在 Nimbalyst 里用 Claude、Codex 还是两个都用，再按回答设置 config.json 里的 use（没有这一行就加上）；start 设成 \"ask\"。只改这两项。"
        };
        var expectedEn = new Dictionary<GuideUse, string>
        {
            [GuideUse.Claude] = "I only use Claude. In its config.json, set use to \"claude\" (add the line if it is missing) and start to \"ask\". Change only those two.",
            [GuideUse.Codex] = "I only use Codex. In its config.json, set use to \"codex\" (add the line if it is missing) and start to \"ask\". Change only those two.",
            [GuideUse.Both] = "I use both Claude and Codex. In its config.json, set use to \"both\" (add the line if it is missing) and start to \"ask\". Change only those two.",
            [GuideUse.Ask] = "First ask me whether I use Claude, Codex or both in Nimbalyst, then set use in config.json to match, adding the line if it is missing. Set start to \"ask\". Change only those two."
        };
        foreach (var use in Enum.GetValues<GuideUse>())
        {
            var zh = GuidePrompt.Skill(TargetApp.Claude, use, DivisionStartMode.Ask); Assert.Contains(expectedZh[use], zh); Assert.StartsWith("请帮我给 Claude 安装一个 skill", zh);
            Assert.Contains("分给不同的模型做", zh); Assert.Contains("不要改我原来的规则文件、设置、权限和回答习惯；如果和我已有的规则有冲突，先告诉我，按我的来。", zh);
            Assert.Contains("如果装好的 config.json 里没有 start 这一项（旧版），告诉我，不要自己加别的。", zh);
            English(() =>
            {
                var en = GuidePrompt.Skill(TargetApp.Claude, use, DivisionStartMode.Ask); Assert.Contains(expectedEn[use], en); Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", en);
                Assert.Contains("hand the parts to different models", en); Assert.Contains("tell me and do not add anything else yourself", en); Assert.Contains("follow mine", en);
            });
        }
        Assert.Contains("start 设成 \"auto\"", GuidePrompt.Skill(TargetApp.Claude, GuideUse.Claude, DivisionStartMode.Auto)); Assert.Contains("start 设成 \"manual\"", GuidePrompt.Skill(TargetApp.Claude, GuideUse.Both, DivisionStartMode.Manual));
    }
    [Fact]
    public void NoPromptAsksForALastingStyleAndTheyCarryNoUserNameOrPath()
    {
        var forbidden = new Regex(@"以后(都|每次|一律)|从现在起|永远|每次回答|每次回复|总是用|from now on|in all future|always (answer|reply|respond)|every (reply|answer|response)", RegexOptions.IgnoreCase);
        void Check(string text) { Assert.DoesNotMatch(forbidden, text); Assert.DoesNotContain(Environment.UserName, text, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain(":\\", text); Assert.DoesNotContain("{", text); }
        Both(_ =>
        {
            Check(GuidePrompt.Setup(GuideFixture.Facts(), "1.0.0", "Windows 11", "https://example.org/docs"));
            foreach (var use in Enum.GetValues<GuideUse>()) foreach (var start in Enum.GetValues<DivisionStartMode>()) { Check(GuidePrompt.Skill(TargetApp.Nimbalyst, use, start)); }
        });
    }
    [Fact]
    public void TheInstallTargetAndTheSwitchButtonOnlyUseTheKeptApps()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(true, C, X, N); host.Current = AppChoice.Apply(host.Current, [X, N]); var view = NewView(host); view.Show(GuidePage.Division); GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Skill);
            Assert.StartsWith("请帮我给 Codex 安装", view.PromptText);
            var text = GuideFixture.Texts(view); Assert.Contains(Loc.Format("guide.btn.switchHost", "Nimbalyst"), text); Assert.DoesNotContain(Loc.Format("guide.btn.switchHost", "Claude"), text);
            var single = Host(true, C, X, N); single.Current = AppChoice.Apply(single.Current, [X]); var one = NewView(single); one.Show(GuidePage.Division); GuideFixture.Invoke(one, "ShowPrompt", GuidePrompt.Kind.Skill);
            Assert.DoesNotContain("换成", GuideFixture.Texts(one));
        });
    }

    // ---- settings ----
    [Fact]
    public void BigTaskAndTaskbarSettingsHaveDefaultsRoundTripAndKeepOtherFields()
    {
        using var f = new ServiceFiles(); var path = f.FilePath("settings.json"); var store = new SettingsStore(path);
        File.WriteAllText(path, "{\"other\":7,\"divisionStart\":\"nonsense\"}");
        var loaded = store.Load(); Assert.Equal(DivisionStartMode.Ask, loaded.DivisionStart); Assert.True(loaded.TaskbarIcon);
        store.Save(loaded with { DivisionStart = DivisionStartMode.Manual, TaskbarIcon = false });
        var again = store.Load(); Assert.Equal(DivisionStartMode.Manual, again.DivisionStart); Assert.False(again.TaskbarIcon); Assert.Contains("\"other\"", File.ReadAllText(path));
        Assert.Equal(DivisionStartMode.Auto, DivisionStarts.Parse("auto")); Assert.Equal("manual", DivisionStarts.Name(DivisionStartMode.Manual));
    }

    // ---- the launcher choice ----
    [Fact]
    public void TheTextEndsExactlyAsDecidedForEveryStartAndChoice()
    {
        Both(english =>
        {
            var roles = english ? "Please use the division method (manager-worker-policy) for this." : "请按分工方法（manager-worker-policy）来做。";
            var direct = english ? "Do this one directly, without roles." : "这次直接做，不用分工。";
            foreach (var start in Enum.GetValues<DivisionStartMode>())
            {
                Assert.Equal("写个报告\n" + roles, RoleChoices.Compose("写个报告", true, RoleChoice.UseRoles, start, C));
                Assert.Equal(start == DivisionStartMode.Manual ? "写个报告" : "写个报告\n" + direct, RoleChoices.Compose("写个报告", true, RoleChoice.JustDo, start, C));
                Assert.Equal("写个报告", RoleChoices.Compose("写个报告", false, RoleChoice.UseRoles, start, C));
            }
            Assert.Contains("manager-worker-policy-nimbalyst", RoleChoices.Compose("x", true, RoleChoice.UseRoles, DivisionStartMode.Ask, N));
            Assert.DoesNotContain("nimbalyst", RoleChoices.Compose("x", true, RoleChoice.UseRoles, DivisionStartMode.Ask, C));
        });
        Assert.Equal(RoleChoice.UseRoles, RoleChoices.Default(DivisionStartMode.Auto)); Assert.Equal(RoleChoice.JustDo, RoleChoices.Default(DivisionStartMode.Ask)); Assert.Equal(RoleChoice.JustDo, RoleChoices.Default(DivisionStartMode.Manual));
        Assert.True(RoleChoices.Available(new PanelSettings(Division: true), true)); Assert.False(RoleChoices.Available(new PanelSettings(Division: true), false)); Assert.False(RoleChoices.Available(new PanelSettings(Division: false), true));
    }
    [Fact]
    public void TheChoiceShowsOnlyWithTextAndANewChatAndTakesARowFromTheList()
    {
        PresentationTests.Sta(() =>
        {
            var view = new LauncherView { Apps = [GuideFixture.App(C), GuideFixture.App(X)], RolesAvailable = true };
            view.Results = [.. Enumerable.Range(0, 4).Select(i => new Recommendation(RecommendationKind.Project, C, "Project " + i, "r", 1, Project: new(C, "p" + i, "Project " + i, [], null, DateTimeOffset.Now, true)))];
            Assert.False(view.RolesShown); Assert.Equal(4, view.VisibleCount);
            view.Input.Text = "write a report"; Assert.True(view.RolesShown); Assert.Equal(3, view.VisibleCount);
            Assert.Equal(RoleChoice.JustDo, view.Roles); view.ToggleRoles(); Assert.Equal(RoleChoice.UseRoles, view.Roles);
            view.NewProject = true; Assert.False(view.RolesShown); view.NewProject = false;
            view.RolesAvailable = false; Assert.False(view.RolesShown);
            view.RolesAvailable = true; view.Apps = [GuideFixture.App(N)]; Assert.False(view.RolesShown);
        });
    }
    [Fact]
    public void TheChoiceRendersInBothLanguagesWithoutCutOffText()
    {
        PresentationTests.Sta(() => Both(english =>
        {
            Motion.Override = false;
            try
            {
                var view = new LauncherView { Apps = [GuideFixture.App(C), GuideFixture.App(X)], RolesAvailable = true, Results = [.. FixtureEn.Recommendations] }; view.Input.Text = "Tidy up last week's meeting notes"; view.Render();
                var text = GuideFixture.Texts(view); Assert.Contains(Loc.Get("launcher.roles.direct"), text); Assert.Contains(Loc.Get("launcher.roles.use"), text);
                Assert.Contains(GuideFixture.Laid(view).OfType<Border>(), b => b.ToolTip as string == Loc.Get("launcher.roles.tip"));
                var root = PresentationTests.RenderRoot(view, view.Width + 22); PresentationTests.Layout(root);
                foreach (var t in PresentationTests.Tree(root).OfType<TextBlock>().Where(t => t.Text.Length > 0 && t.ActualWidth > 0 && t.TextWrapping == TextWrapping.NoWrap))
                { t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); Assert.True(t.DesiredSize.Width - t.Margin.Left - t.Margin.Right <= t.ActualWidth + .6, (english ? "en" : "zh") + " cut off " + t.Text); }
                ((Border)root).Child = null;
                PresentationTests.Save((english ? "en" : "zh") + "-9-launcher-roles", view, "single-ai");
            }
            finally { Motion.Override = null; }
        }));
    }

    // ---- desktop shortcut (temporary folder only) ----
    private static (string Folder, string Exe, Action Cleanup) Temp(string exeFolder = "测试 folder")
    {
        var root = Path.Combine(Path.GetTempPath(), "aikeypad-" + Guid.NewGuid().ToString("N")); var desktop = Directory.CreateDirectory(Path.Combine(root, "desktop")).FullName;
        var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(root, exeFolder)).FullName, "AI Keypad.exe"); File.WriteAllText(exe, "x");
        return (desktop, exe, () => Directory.Delete(root, true));
    }
    [Fact]
    public void ADesktopIconIsCreatedOnceFoundByTargetAndRemovedWithoutTouchingOtherFiles()
    {
        var (folder, exe, cleanup) = Temp(); try
        {
            var other = Path.Combine(folder, "notes.txt"); File.WriteAllText(other, "mine");
            var shortcut = new DesktopShortcut(folder, exe, () => "AI Keypad");
            Assert.Equal(DesktopIconState.Off, shortcut.State()); Assert.Equal(DesktopIconResult.Done, shortcut.Create()); Assert.Equal(DesktopIconState.On, shortcut.State());
            Assert.True(File.Exists(Path.Combine(folder, "AI Keypad.lnk"))); Assert.Equal(DesktopIconResult.Unchanged, shortcut.Create()); Assert.Single(Directory.GetFiles(folder, "*.lnk"));
            Assert.Equal(AppIdentity.AppUserModelId, shortcut.ReadAppId(shortcut.FilePath));
            Assert.Equal(DesktopIconResult.Done, shortcut.Remove()); Assert.Equal(DesktopIconState.Off, shortcut.State()); Assert.Equal("mine", File.ReadAllText(other)); Assert.Equal(DesktopIconResult.Unchanged, shortcut.Remove());
        }
        finally { cleanup(); }
    }
    [Fact]
    public void ASameNamedFileThatPointsElsewhereIsNeverReplacedOrDeletedAndAnyShortcutToThisProgramCountsAsOn()
    {
        var (folder, exe, cleanup) = Temp(); try
        {
            var path = Path.Combine(folder, "AI Keypad.lnk"); File.WriteAllText(path, "not a shortcut");
            var shortcut = new DesktopShortcut(folder, exe, () => "AI Keypad");
            Assert.Equal(DesktopIconState.NameTaken, shortcut.State()); Assert.Equal(DesktopIconResult.NameTaken, shortcut.Create()); Assert.Equal(DesktopIconResult.NameTaken, shortcut.Remove()); Assert.Equal("not a shortcut", File.ReadAllText(path));
            File.Delete(path);
            var handmade = new DesktopShortcut(folder, exe, () => "My own name"); Assert.Equal(DesktopIconResult.Done, handmade.Create());
            Assert.Equal(DesktopIconState.On, shortcut.State()); Assert.Equal(DesktopIconResult.Unchanged, shortcut.Create()); Assert.Equal(DesktopIconResult.OtherKept, shortcut.Remove()); Assert.True(File.Exists(handmade.FilePath));
            File.Delete(handmade.FilePath);
            var elsewhere = Temp("other"); try { var foreign = new DesktopShortcut(folder, elsewhere.Exe, () => "AI Keypad"); Assert.Equal(DesktopIconResult.Done, foreign.Create()); Assert.Equal(DesktopIconResult.NameTaken, shortcut.Remove()); Assert.True(File.Exists(path)); } finally { elsewhere.Cleanup(); }
        }
        finally { cleanup(); }
    }
    [Fact]
    public void TheIconIsNamedForTheLanguageAndAMissingFolderIsAPlainFailure()
    {
        var (folder, exe, cleanup) = Temp(); try
        {
            var zh = new DesktopShortcut(folder, exe); Assert.EndsWith("AI 小键盘.lnk", zh.FilePath); Assert.Equal(DesktopIconResult.Done, zh.Create());
            English(() => { var en = new DesktopShortcut(folder, exe); Assert.EndsWith("AI Keypad.lnk", en.FilePath); Assert.Equal(DesktopIconState.On, en.State()); Assert.Equal(DesktopIconResult.Unchanged, en.Create()); });
            Assert.Equal(DesktopIconResult.Failed, new DesktopShortcut(Path.Combine(folder, "missing"), exe).Create()); Assert.Equal(DesktopIconState.Off, new DesktopShortcut(Path.Combine(folder, "missing"), exe).State());
            Assert.NotEqual(DesktopShortcut.RealDesktop, folder);
        }
        finally { cleanup(); }
    }

    // ---- taskbar ----
    [Theory]
    [InlineData(true, true, false, true)] [InlineData(true, false, false, false)] [InlineData(true, true, true, true)] [InlineData(true, false, true, true)]
    [InlineData(false, true, false, false)] [InlineData(false, false, false, false)] [InlineData(false, true, true, true)] [InlineData(false, false, true, true)]
    public void TheTaskbarButtonFollowsTheSettingAndTheState(bool setting, bool visible, bool minimized, bool expected) => Assert.Equal(expected, TaskbarPolicy.ShowButton(setting, visible, minimized));
    [Fact]
    public void TaskbarClicksCollapseAShownPanelAndRestoreACollapsedOneAndNothingElseIsTouched()
    {
        Assert.Equal(TaskbarCommand.Collapse, TaskbarMessages.Decide(0x0112, 0xF020, true, false));
        Assert.Equal(TaskbarCommand.None, TaskbarMessages.Decide(0x0112, 0xF020, false, false));
        Assert.Equal(TaskbarCommand.Restore, TaskbarMessages.Decide(0x0112, 0xF120, false, true));
        Assert.Equal(TaskbarCommand.None, TaskbarMessages.Decide(0x0112, 0xF120, true, false));
        Assert.Equal(TaskbarCommand.Collapse, TaskbarMessages.Decide(0x0112, 0xF023, true, false));
        foreach (var message in new[] { 0x0006, 0x001C, 0x0086, 0x0021, 0x0005 }) Assert.Equal(TaskbarCommand.None, TaskbarMessages.Decide(message, 0xF020, true, false));
    }
    [Fact]
    public void TheWindowStateShowsTheButtonForShownMinimizedHiddenAndRestoredPanelsAndRevealsHiddenOrMinimizedOnes()
    {
        PresentationTests.Sta(() =>
        {
            foreach (var setting in new[] { true, false })
            {
                var window = new Window { WindowStyle = WindowStyle.None, ShowActivated = false, Width = 40, Height = 40, Left = -20000, Top = -20000, ShowInTaskbar = false };
                var state = new PanelWindowState(window, () => setting); var shown = 0;
                try
                {
                    Assert.True(state.Reveal(() => { shown++; window.Show(); })); Assert.Equal(1, shown); state.SyncTaskbar(); Assert.Equal(setting, window.ShowInTaskbar);
                    Assert.False(state.Reveal(() => shown++)); Assert.Equal(1, shown);
                    state.Minimize(() => { }); Assert.True(window.ShowInTaskbar); Assert.True(state.Reveal(() => { shown++; state.Restore(); })); Assert.Equal(2, shown); Assert.Equal(setting, window.ShowInTaskbar);
                    window.Hide(); state.SyncTaskbar(); Assert.False(window.ShowInTaskbar); Assert.True(state.Reveal(() => { shown++; window.Show(); state.SyncTaskbar(); })); Assert.Equal(setting, window.ShowInTaskbar);
                }
                finally { window.Close(); }
            }
        });
    }
    [Fact]
    public void TheMainMenuHasNoMoreItemsThanBeforeAndTheNewOnesLiveInSubmenus()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null && !File.Exists(Path.Combine(d.FullName, "build.ps1"))) d = d.Parent;
        var source = File.ReadAllText(Path.Combine(d!.FullName, "src", "AiKeypad", "MicroTrayIcon.cs"));
        var list = Regex.Match(source, @"_menu\.Items\.AddRange\(\[(?<items>[^\]]*)\]").Groups["items"].Value;
        var count = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        // Before this change the list held 16 entries (startup, ask, division, division guide and others listed one by one).
        Assert.True(count <= 16, "main menu items: " + count);
        Assert.Contains("_whereItem.DropDownItems.AddRange([_startupItem, _desktopItem, _taskbarItem])", source);
        Assert.Contains("_divisionMenu.DropDownItems.AddRange([_divisionItem, _startMenu, _divisionGuide])", source);
    }

    // ---- rendering of the tutorial: the page fits without a scroll bar ----
    [Fact]
    public void EveryTutorialPageFitsItsBodyWithoutAScrollBarAndShowsItsPageNumber()
    {
        PresentationTests.Sta(() => Both(english =>
        {
            Motion.Override = false;
            try
            {
                var host = Host(false, C, X, N); host.Detected = GuideFixture.Facts(login: false); host.Startup = true; var view = NewView(host); var lang = english ? "en" : "zh";
                foreach (var palette in english ? [Theme.Palettes[0]] : Theme.Palettes)
                {
                    Theme.Apply(palette.Id);
                    var number = 0;
                    foreach (var page in GuideFlow.Main)
                    {
                        view.Show(page); number++;
                        var all = GuideFixture.Laid(view); Assert.Empty(all.OfType<ScrollViewer>());
                        Assert.Contains(Loc.Format("guide.page", number, 4), all.OfType<TextBlock>().Select(t => t.Text));
                        var surface = all.OfType<SoftSurface>().Single(s => s.Child is Grid grid && AutomationProperties.GetName(grid) == view.Heading);
                        var content = (Grid)surface.Child;
                        // Every line of text must end inside the card: a clipped last line is what a missed overflow looks like.
                        foreach (var t in all.OfType<TextBlock>().Where(t => t.Text.Length > 0 && t.ActualHeight > 0 && t.IsDescendantOf(surface)))
                        {
                            var bottom = t.TransformToAncestor(surface).Transform(new Point(0, t.ActualHeight)).Y;
                            Assert.True(bottom <= surface.ActualHeight - 6, lang + " " + palette.Id + " " + page + ": '" + t.Text + "' ends at " + bottom + " of " + surface.ActualHeight);
                        }
                        if (palette.Id == "green") PresentationTests.Save(lang + "-" + page.ToString().ToLowerInvariant(), view, "single-ai");
                    }
                }
            }
            finally { Theme.Apply("green"); Motion.Override = null; }
        }));
    }
    [Fact]
    public void ClosingTheTutorialAtAnyPageMarksItSeenSoItDoesNotOpenByItselfAgain()
    {
        PresentationTests.Sta(() =>
        {
            foreach (var page in GuideFlow.Main) { var host = Host(false, C); var view = NewView(host); view.Show(page); view.Finished = () => { }; view.HandleKey(Key.Escape); Assert.True(host.Current.GuideSeen, page.ToString()); Assert.False(GuideFlow.ShowAtStartup(host.Current)); }
        });
    }
}
