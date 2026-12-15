using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AiKeypad;

namespace AiKeypad.Tests;

// Fix round 1: the start-up position, the taskbar click, the desktop icon switch, the launcher's new-chat row and the install text.
[Collection("Presentation")]
public sealed class SingleAiFix1Tests
{
    private static readonly TargetApp C = TargetApp.Claude, X = TargetApp.Codex;
    private static string Source(string file)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null && !File.Exists(Path.Combine(d.FullName, "build.ps1"))) d = d.Parent;
        return File.ReadAllText(Path.Combine(d!.FullName, "src", "AiKeypad", file));
    }
    private static void English(Action action) { Loc.Choose(UiLanguage.English, "en-US"); try { action(); } finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); } }

    // ---- A. start-up position ----
    // One 3840x2160 screen; the collapsed panel is about 364 x 128.5 DIP wide and high, the work area loses the taskbar.
    private static readonly MonitorArea Screen175 = new(new(0, 0, 3840, 2090), 1.75, true), Screen150 = new(new(0, 0, 3840, 2100), 1.5, true);

    [Theory]
    [InlineData(1.75, 2090, 637, 225, 3203)]
    [InlineData(1.5, 2100, 546, 194, 3294)]
    public void ACollapsedPanelAtTheBottomKeepsItsSavedAnchorAndOnlyTheDrawnPlaceIsClamped(double scale, int workHeight, int width, int height, int drawnLeft)
    {
        var monitor = new MonitorArea(new(0, 0, 3840, workHeight), scale, true);
        var restored = PositionStore.Restore(3294, 1865, [monitor]);
        Assert.Equal((3294, 1865), (restored.Left, restored.Top));
        var anchor = new PanelAnchor(); anchor.Place(restored.Left, restored.Top);
        Assert.Equal((drawnLeft, 1865), anchor.Resolve(width, height, monitor.Work));
        // Expanded (taller) and collapsed again: back at the same place, the anchor never moved.
        Assert.Equal(workHeight - (int)Math.Ceiling(600 * scale), anchor.Resolve(width, (int)Math.Ceiling(600 * scale), monitor.Work).Top);
        Assert.Equal((drawnLeft, 1865), anchor.Resolve(width, height, monitor.Work)); Assert.Equal((3294, 1865), (anchor.Left, anchor.Top));
    }
    [Fact]
    public void AChangeOfScaleThereAndBackLeavesTheAnchorWhereItWas()
    {
        var anchor = new PanelAnchor(); anchor.Place(3294, 1865);
        Assert.False(anchor.Recover([Screen175])); Assert.False(anchor.Recover([Screen150])); Assert.False(anchor.Recover([Screen175]));
        Assert.Equal((3294, 1865), (anchor.Left, anchor.Top));
    }
    [Fact]
    public void ACornerOnTheEdgeIsPulledInOnlyUntilItCanBeGrabbedAndAnOffScreenOneGoesToTheDefault()
    {
        var near = PositionStore.Restore(3830, 2085, [Screen175]); Assert.Equal((3800, 2066), (near.Left, near.Top));
        var inside = PositionStore.Restore(1900, 1000, [new MonitorArea(new(0, 0, 1920, 1040), 1, true)]); Assert.Equal((1880, 1000), (inside.Left, inside.Top));
        var off = PositionStore.Restore(3840, 100, [Screen175]); var def = PositionStore.Restore(null, null, [Screen175]); Assert.Equal((def.Left, def.Top), (off.Left, off.Top));
        var anchor = new PanelAnchor(); anchor.Place(3830, 2085); Assert.True(anchor.Recover([Screen175])); Assert.Equal((3800, 2066), (anchor.Left, anchor.Top));
        Assert.False(anchor.Recover([Screen175]));
    }

    // ---- B. a click on the taskbar button ----
    private const int Activate = 0x0006, SysCommand = 0x0112, Minimize = 0xF020, Restore = 0xF120;
    private static TaskbarCommand Click(string source, bool presented = true, bool minimized = false, long sinceRestore = 60_000, int wParam = 1) =>
        TaskbarMessages.Decide(Activate, wParam, presented, minimized, source, sinceRestore);

    [Theory]
    [InlineData("Shell_TrayWnd")] [InlineData("Shell_SecondaryTrayWnd")] [InlineData("TaskListThumbnailWnd")]
    public void ActivationFromTheTaskbarOfAShownPanelCollapsesIt(string source)
    {
        Assert.Equal(TaskbarCommand.Collapse, Click(source)); Assert.Equal(TaskbarCommand.Collapse, Click(source, wParam: 2));
        Assert.True(TaskbarSource.IsTaskbar(source));
    }
    [Theory]
    [InlineData("")] [InlineData("Chrome_WidgetWin_1")] [InlineData("MultitaskingViewFrame")] [InlineData("XamlExplorerHostIslandWindow")] [InlineData("Progman")]
    public void ActivationFromAnywhereElseLeavesThePanelAlone(string source)
    {
        Assert.Equal(TaskbarCommand.None, Click(source)); Assert.False(TaskbarSource.IsTaskbar(source));
    }
    [Fact]
    public void LosingActivationAHiddenOrCollapsedPanelAndOtherMessagesNeverCollapse()
    {
        Assert.Equal(TaskbarCommand.None, Click("Shell_TrayWnd", wParam: 0));
        Assert.Equal(TaskbarCommand.None, Click("Shell_TrayWnd", presented: false));
        Assert.Equal(TaskbarCommand.None, Click("Shell_TrayWnd", presented: false, minimized: true));
        foreach (var message in new[] { 0x0007, 0x0021, 0x001C, 0x0086 }) Assert.Equal(TaskbarCommand.None, TaskbarMessages.Decide(message, 1, true, false, "Shell_TrayWnd", 60_000));
    }
    [Fact]
    public void ACollapsedPanelRestoresAndTheActivationRightAfterOnlyHandsTheFocusBack()
    {
        Assert.Equal(TaskbarCommand.Restore, TaskbarMessages.Decide(SysCommand, Restore, false, true, "", long.MaxValue));
        Assert.Equal(TaskbarCommand.ReturnFocus, Click("Shell_TrayWnd", sinceRestore: 0)); Assert.Equal(TaskbarCommand.ReturnFocus, Click("TaskListThumbnailWnd", sinceRestore: 499));
        Assert.Equal(TaskbarCommand.Collapse, Click("Shell_TrayWnd", sinceRestore: 500));
        Assert.Equal(TaskbarCommand.None, Click("Chrome_WidgetWin_1", sinceRestore: 10));
    }
    [Fact]
    public void TwoQuickClicksCollapseThenRestoreAndTheActivationThatFollowsDoesNotCollapseAgain()
    {
        var shown = true; long since = 60_000; var seen = new List<TaskbarCommand>();
        void Send(int message, int wParam, string source, long elapsed)
        {
            since = since == long.MaxValue ? since : since + elapsed;
            var command = TaskbarMessages.Decide(message, wParam, shown, !shown, source, since); seen.Add(command);
            if (command == TaskbarCommand.Collapse) shown = false;
            if (command == TaskbarCommand.Restore) { shown = true; since = 0; }
        }
        Send(Activate, 1, "Shell_TrayWnd", 0);        // first click: collapses
        Send(SysCommand, Restore, "", 150);           // second click: restores
        Send(Activate, 1, "Shell_TrayWnd", 40);       // the activation that comes with the restore: not another collapse
        Assert.Equal([TaskbarCommand.Collapse, TaskbarCommand.Restore, TaskbarCommand.ReturnFocus], seen); Assert.True(shown);
        Send(Activate, 1, "Shell_TrayWnd", 3000);     // a later click collapses again
        Assert.Equal(TaskbarCommand.Collapse, seen[^1]);
    }
    [Fact]
    public void TheMinimizeCommandStillCollapsesAndTheKeyboardOrTrayOpeningIsNotTreatedAsATaskbarClick()
    {
        Assert.Equal(TaskbarCommand.Collapse, TaskbarMessages.Decide(SysCommand, Minimize, true, false));
        // The wrapper reports no source while a keyboard or tray opening is under way, so the same message does nothing.
        Assert.Equal(TaskbarCommand.None, Click(""));
        var source = Source("MainWindow.xaml.cs");
        Assert.Matches(@"ShowPanelWithKeyboard\(\)\s*\{[^}]*_keyboardOpening", source);
    }

    // ---- C. the desktop icon switch ----
    private static (string Folder, string Exe, Action Cleanup) Temp()
    {
        var root = Path.Combine(Path.GetTempPath(), "aikeypad-" + Guid.NewGuid().ToString("N")); var desktop = Directory.CreateDirectory(Path.Combine(root, "desktop")).FullName;
        var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "app")).FullName, "AI Keypad.exe"); File.WriteAllText(exe, "x");
        return (desktop, exe, () => Directory.Delete(root, true));
    }
    [Fact]
    public void SwitchingTheLanguageDoesNotStopTheIconFromBeingTurnedOff()
    {
        var (folder, exe, cleanup) = Temp(); try
        {
            Assert.Equal(DesktopIconResult.Done, new DesktopShortcut(folder, exe, () => "AI 小键盘").Create());
            var english = new DesktopShortcut(folder, exe, () => "AI Keypad");
            Assert.Equal(DesktopIconState.On, english.State()); Assert.Equal(DesktopIconResult.Done, english.Remove());
            Assert.Empty(Directory.GetFiles(folder, "*.lnk")); Assert.Equal(DesktopIconState.Off, english.State());
            Assert.Equal(DesktopIconResult.Done, new DesktopShortcut(folder, exe, () => "AI Keypad").Create());
            Assert.Equal(DesktopIconResult.Done, new DesktopShortcut(folder, exe, () => "AI 小键盘").Remove()); Assert.Empty(Directory.GetFiles(folder, "*.lnk"));
        }
        finally { cleanup(); }
    }
    [Fact]
    public void TheTwoShortcutNamesAreTheOnesInTheTextTables()
    {
        Assert.Equal(DesktopShortcut.ChineseName, Loc.Get("desktop.name")); English(() => Assert.Equal(DesktopShortcut.EnglishName, Loc.Get("desktop.name")));
    }
    [Fact]
    public void AShortcutTheUserNamedHimselfIsNotDeletedAndTheUserIsToldSo()
    {
        var (folder, exe, cleanup) = Temp(); try
        {
            var mine = new DesktopShortcut(folder, exe, () => "My own name"); Assert.Equal(DesktopIconResult.Done, mine.Create());
            var ours = new DesktopShortcut(folder, exe, () => "AI Keypad");
            Assert.Equal(DesktopIconResult.OtherKept, ours.Remove()); Assert.True(File.Exists(mine.FilePath));
            // Both there: ours goes, the user's stays, and he is told.
            File.Delete(mine.FilePath); Assert.Equal(DesktopIconResult.Done, ours.Create()); File.Copy(ours.FilePath, mine.FilePath);
            Assert.Equal(DesktopIconResult.OtherKept, ours.Remove()); Assert.False(File.Exists(ours.FilePath)); Assert.True(File.Exists(mine.FilePath));
        }
        finally { cleanup(); }
        Assert.Equal("桌面上还有一个你自己建的图标，没有动它。", Loc.Get("desktop.other"));
        English(() => Assert.Equal("There is another icon you made yourself. It was left alone.", Loc.Get("desktop.other")));
        Assert.Contains("DesktopIconResult.OtherKept", Source("MainWindow.xaml.cs"));
    }
    private static GuideView NewView(FakeGuideHost host) => new(host, new GuideLinks("", ""), "1.0.0", "Windows 11");
    private static FakeGuideHost Host(bool seen, bool desktopOn) => new()
    {
        Current = new PanelSettings(Division: false) { GuideSeen = seen }, Desktop = desktopOn,
        Detected = new([.. new[] { C, X }.Select(id => new GuideApp(GuideFixture.App(id), AppReadiness.Ready, true, true, UsageState.None))])
    };
    private static void ClickSwitch(GuideView view, string key) =>
        GuideFixture.Laid(view).OfType<Button>().First(b => AutomationProperties.GetName(b) == Loc.Get(key)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    [Fact]
    public void TheTutorialDoesNothingToTheDesktopWhenTheSwitchIsUnchangedAndDeletesOnlyOnOnToOff()
    {
        PresentationTests.Sta(() =>
        {
            var same = Host(true, desktopOn: true); var view = NewView(same); view.Show(GuidePage.Place); view.HandleKey(Key.Enter);
            Assert.Equal("place:-,True", same.Calls.Single(c => c.StartsWith("place:")));
            var off = Host(true, desktopOn: true); var v2 = NewView(off); v2.Show(GuidePage.Place); ClickSwitch(v2, "guide.place.desktop"); v2.HandleKey(Key.Enter);
            Assert.Equal("place:False,True", off.Calls.Single(c => c.StartsWith("place:")));
            var wasOff = Host(true, desktopOn: false); var v3 = NewView(wasOff); v3.Show(GuidePage.Place); v3.HandleKey(Key.Enter);
            Assert.Equal("place:-,True", wasOff.Calls.Single(c => c.StartsWith("place:")));
            var first = Host(false, desktopOn: false); var v4 = NewView(first); v4.Show(GuidePage.Place); v4.HandleKey(Key.Enter);
            Assert.Equal("place:True,True", first.Calls.Single(c => c.StartsWith("place:")));
        });
    }
    [Fact]
    public void TheTutorialLooksAtTheDesktopOncePerVisitNotOnEveryRedraw()
    {
        PresentationTests.Sta(() =>
        {
            var host = Host(true, desktopOn: true); var view = NewView(host); view.Show(GuidePage.Place);
            for (var i = 0; i < 4; i++) ClickSwitch(view, "guide.place.taskbar");
            Assert.Equal(1, host.DesktopReads);
            view.Show(GuidePage.Apps); view.Show(GuidePage.Place); Assert.Equal(2, host.DesktopReads);
        });
    }
    [Fact]
    public void TheMenuLooksAtTheDesktopOnlyWhenTheWhereSubmenuOpens()
    {
        var source = Source("MicroTrayIcon.cs");
        var refresh = Regex.Match(source, @"private void Refresh\(\)(?<body>.*?)\n    \}", RegexOptions.Singleline).Groups["body"].Value; Assert.NotEmpty(refresh);
        Assert.DoesNotContain("DesktopIcon()", refresh);
        Assert.Matches(@"_whereItem\.DropDownOpening \+= [^;]*DesktopIcon\(\)", source);
    }

    // ---- D. the "new chat in X" row of the launcher ----
    private static LauncherView View(string text, DivisionStartMode start, bool available = true)
    {
        var view = new LauncherView { Apps = [GuideFixture.App(C), GuideFixture.App(X)], RolesAvailable = available }; view.Input.Text = text; view.Roles = RoleChoices.Default(start); return view;
    }
    private static Recommendation NewChat => new(RecommendationKind.DirectConversation, X, "New chat in Codex", "r", 0);
    private static Recommendation ProjectRow => new(RecommendationKind.Project, C, "P", "r", 1, Project: new(C, "p", "P", [], null, DateTimeOffset.Now, true));
    private static Recommendation ChatRow => new(RecommendationKind.Conversation, C, "Old chat", "r", 1, Conversation: new(C, "id", "Old chat", ConversationStatus.Idle, DateTimeOffset.Now));
    [Fact]
    public void ANewChatWithNoProjectGetsTheSameRolesLineAsTheDirectPathAndNothingElseDoes()
    {
        PresentationTests.Sta(() =>
        {
            foreach (var start in Enum.GetValues<DivisionStartMode>())
            {
                var view = View("写个报告", start); view.Roles = RoleChoice.UseRoles;
                Assert.Equal(RoleChoices.Compose("写个报告", true, RoleChoice.UseRoles, start, X), view.TextFor(NewChat, start));
                Assert.Contains("manager-worker-policy", view.TextFor(NewChat, start));
                Assert.Equal("写个报告", view.TextFor(ProjectRow, start)); Assert.Equal("写个报告", view.TextFor(ChatRow, start));
                view.Roles = RoleChoice.JustDo;
                Assert.Equal(RoleChoices.Compose("写个报告", true, RoleChoice.JustDo, start, X), view.TextFor(NewChat, start));
            }
            Assert.Equal("写个报告", View("写个报告", DivisionStartMode.Ask, available: false).TextFor(NewChat, DivisionStartMode.Ask));
        });
    }
    [Fact]
    public void AnInputOfOnlySpacesShowsNoChoiceAndAddsNoText()
    {
        PresentationTests.Sta(() =>
        {
            var view = View("   ", DivisionStartMode.Auto); view.Results = [.. Enumerable.Range(0, 4).Select(i => ProjectRow with { Title = "P" + i, Project = new(C, "p" + i, "P" + i, [], null, DateTimeOffset.Now, true) })];
            Assert.False(view.RolesShown); Assert.Equal(4, view.VisibleCount);
            Assert.Equal("   ", view.TextFor(NewChat, DivisionStartMode.Auto));
            Assert.Equal("  ", RoleChoices.Compose("  ", true, RoleChoice.UseRoles, DivisionStartMode.Auto, X));
            Assert.Contains("_view.TextFor(", Source("LauncherWindow.cs"));
        });
    }

    // ---- E. the install text ----
    [Fact]
    public void TheInstallTextNoLongerContradictsItselfAboutAMissingUseLine()
    {
        var zh = GuidePrompt.Skill(TargetApp.Claude, GuideUse.Claude, DivisionStartMode.Ask);
        Assert.Contains("如果装好的 config.json 里没有 start 这一项（旧版），告诉我，不要自己加别的。", zh); Assert.DoesNotContain("README 里没有 use 或 start", zh);
        Assert.Contains("没有这一行就加上", zh);
        English(() =>
        {
            var en = GuidePrompt.Skill(TargetApp.Claude, GuideUse.Claude, DivisionStartMode.Ask);
            Assert.Contains("If the installed config.json has no start setting (an older version), tell me and do not add anything else yourself.", en);
            Assert.DoesNotContain("README has no setting called use or start", en);
            Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", en);
        });
    }
}
