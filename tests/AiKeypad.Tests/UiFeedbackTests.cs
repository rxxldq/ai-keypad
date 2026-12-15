using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Xunit;
using AiKeypad;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public class UiFeedbackTests
{
    [Theory]
    [InlineData("https://rxxldq.club/", true)]
    [InlineData("https://rxxldq.club.example/", false)]
    [InlineData("mailto:rxxldq@gmail.com", true)]
    [InlineData("mailto:someone", false)]
    public void ContactAddressesMustMatchExactly(string address, bool allowed) =>
        Assert.Equal(allowed, OpenLinks.IsAllowed(address == "mailto:someone" ? address + "@" + "example.org" : address));

    [Fact]
    public void TutorialPlacementShowsNamesAndKeepsAccessibleHelp()
    {
        PresentationTests.Sta(() =>
        {
            var view = new GuideView(new FakeGuideHost());
            view.Show(GuidePage.Place);
            Assert.DoesNotContain(Loc.Get("guide.place.desktop.desc"), GuideFixture.Texts(view));
            Assert.Contains(GuideFixture.Laid(view).OfType<Control>(),
                control => System.Windows.Automation.AutomationProperties.GetHelpText(control).Length > 0);
        });
    }
    [Fact]
    public void SettingsSaveImmediatelyAndPreventAnEmptyAppSelection()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost { Current = AppChoice.Apply(new PanelSettings(), [TargetApp.Codex]) };
            var view = new GuideView(host);
            view.Show(GuidePage.Settings);
            Button Named(string name) => GuideFixture.Laid(view).OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
            void Click(string name) => Named(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(Named("Codex").IsEnabled);
            Click("Claude");
            Assert.True(Named("Codex").IsEnabled);
            Click("Codex");
            Assert.False(Named("Claude").IsEnabled);
            Click(Loc.Get("guide.place.desktop"));
            Click(Loc.Get("guide.place.taskbar"));
            Click(Loc.Get("guide.place.startup"));
            Assert.True(host.Desktop && host.Startup);
            Assert.False(host.Current.TaskbarIcon);
            Click(Loc.Get("theme.blue"));
            Assert.Equal("blue", host.Current.Theme);
            var old = Loc.Choice;
            try
            {
                Click(Loc.Get("tray.lang.en"));
                Assert.Equal("en", host.Current.Language);
                Assert.Equal("Settings", view.Heading);
            }
            finally { Loc.Choose(old); Theme.Apply("green"); }
            Assert.Equal(1, host.DesktopReads);
        });
    }

    [Theory]
    [InlineData(true, false, false, "claude", 1)]
    [InlineData(false, true, false, "codex", 1)]
    [InlineData(true, true, false, "both", 2)]
    [InlineData(false, false, true, null, 1)]
    public void RolesInstallOnlyIntoSelectedHosts(bool claude, bool codex, bool nim, string? use, int count)
    {
        using var tree = new ServiceFiles();
        var home = Directory.CreateDirectory(tree.FilePath("home")).FullName;
        var bundle = MakeBundle(tree);
        foreach (var app in new[] { ".claude", ".codex" }) Directory.CreateDirectory(Path.Combine(home, app));
        var selected = new List<TargetApp>();
        if (claude) selected.Add(TargetApp.Claude);
        if (codex) selected.Add(TargetApp.Codex);
        if (nim) selected.Add(TargetApp.Nimbalyst);
        var installer = new RolesInstaller(home, bundle, () => false);
        var result = installer.Apply(selected, DivisionStartMode.Auto);
        Assert.Empty(result.Errors);
        Assert.True(result.Succeeded && result.NeedsNode);
        Assert.Equal(count, result.Applied);
        var configs = Directory.GetFiles(home, "config.json", SearchOption.AllDirectories);
        Assert.Equal(count, configs.Length);
        foreach (var path in configs)
        {
            var json = File.ReadAllText(path);
            Assert.Contains("\"start\": \"auto\"", json);
            if (use is not null) Assert.Contains($"\"use\": \"{use}\"", json);
            else Assert.DoesNotContain("\"use\"", json);
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "LICENSE")));
        }
        result = installer.Apply([], null);
        Assert.Empty(result.Errors);
        Assert.Equal(count, result.Applied);
        foreach (var path in configs) Assert.Contains("\"start\": \"manual\"", File.ReadAllText(path));
    }

    [Fact]
    public void MenuUpdatesExistingRolesButDoesNotInstallMissingSkills()
    {
        using var tree = new ServiceFiles();
        Directory.CreateDirectory(tree.FilePath(".claude"));
        var installed = Directory.CreateDirectory(tree.FilePath(".codex/skills/manager-worker-policy")).FullName;
        var config = Path.Combine(installed, "config.json");
        File.WriteAllText(config, """{"start":"manual"}""");
        var result = new RolesInstaller(tree.Root, MakeBundle(tree), () => true)
            .Apply([TargetApp.Claude, TargetApp.Codex], DivisionStartMode.Auto, installMissing: false);
        Assert.Equal(1, result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(result.Errors);
        Assert.False(Directory.Exists(tree.FilePath(".claude/skills")));
        Assert.Contains("\"start\":\"auto\"", File.ReadAllText(config));
    }

    [Fact]
    public void ExistingRolesKeepAllOtherBytesAndFiles()
    {
        using var tree = new ServiceFiles();
        var directory = Directory.CreateDirectory(tree.FilePath(".codex/skills/manager-worker-policy")).FullName;
        var config = Path.Combine(directory, "config.json");
        const string original = "{\r\n\t\"start\": \"ask\",\r\n\t\"use\": \"both\",\r\n\t\"nested\": {\"start\": 0}\r\n}\r\n";
        File.WriteAllText(config, original);
        File.WriteAllText(Path.Combine(directory, "SKILL.md"), "original");
        var result = new RolesInstaller(tree.Root, tree.FilePath("absent"), () => true).Apply([TargetApp.Codex], DivisionStartMode.Manual);
        Assert.True(result.Succeeded);
        Assert.Equal(original.Replace("\"ask\"", "\"manual\"").Replace("\"both\"", "\"codex\""), File.ReadAllText(config));
        Assert.Equal("original", File.ReadAllText(Path.Combine(directory, "SKILL.md")));
        Assert.Equal(2, Directory.GetFiles(directory).Length);
    }

    [Theory]
    [InlineData("{bad", false)]
    [InlineData("{\"unrelated\": true}", false)]
    [InlineData("{\"start\": \"ask\"}", true)]
    public void InvalidOrReadOnlyConfigIsUntouched(string original, bool readOnly)
    {
        using var tree = new ServiceFiles();
        var directory = Directory.CreateDirectory(tree.FilePath(".claude/skills/manager-worker-policy")).FullName;
        var config = Path.Combine(directory, "config.json");
        File.WriteAllText(config, original);
        if (readOnly) File.SetAttributes(config, FileAttributes.ReadOnly);
        try
        {
            var result = new RolesInstaller(tree.Root, tree.FilePath("absent"), () => true).Apply([TargetApp.Claude], DivisionStartMode.Auto);
            Assert.Single(result.Errors);
            Assert.Equal(original, File.ReadAllText(config));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally { if (readOnly) File.SetAttributes(config, FileAttributes.Normal); }
    }

    [Fact]
    public void MissingHomeCannotFallBackToTheWorkingDirectory()
    {
        using var tree = new ServiceFiles();
        var result = new RolesInstaller("", MakeBundle(tree), () => true).Apply([TargetApp.Claude], DivisionStartMode.Ask);
        Assert.False(result.Succeeded);
        Assert.Single(result.Errors);
    }

    [Fact]
    public void LocalHostJunctionAllowsInstallingIntoItsRealDirectory()
    {
        using var tree = new ServiceFiles();
        var real = Directory.CreateDirectory(tree.FilePath("host")).FullName;
        var link = tree.FilePath(".claude");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /c mklink /j \"{link}\" \"{real}\"",
            CreateNoWindow = true, UseShellExecute = false
        });
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            var result = new RolesInstaller(tree.Root, MakeBundle(tree), () => true).Apply([TargetApp.Claude], DivisionStartMode.Auto);
            Assert.True(result.Succeeded);
            Assert.True(File.Exists(Path.Combine(real, "skills", PublicLinks.PolicyRepo, "config.json")));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ARedirectedSkillDirectoryCannotChangeItsTarget()
    {
        using var tree = new ServiceFiles();
        var outside = Directory.CreateDirectory(tree.FilePath("outside")).FullName;
        var config = Path.Combine(outside, "config.json");
        const string original = """{"start":"ask"}""";
        File.WriteAllText(config, original);
        var parent = Directory.CreateDirectory(tree.FilePath(".claude/skills")).FullName;
        var link = Path.Combine(parent, PublicLinks.PolicyRepo);
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/d /c mklink /j \"{link}\" \"{outside}\"",
            CreateNoWindow = true, UseShellExecute = false
        });
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
        try
        {
            var result = new RolesInstaller(tree.Root, MakeBundle(tree), () => true).Apply([TargetApp.Claude], DivisionStartMode.Auto);
            Assert.Single(result.Errors);
            Assert.Equal(original, File.ReadAllText(config));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void FailedStagedConfigLeavesNoPartialSkillAndMissingHostIsSkipped()
    {
        using var tree = new ServiceFiles();
        Directory.CreateDirectory(tree.FilePath(".claude"));
        var bundle = MakeBundle(tree);
        File.WriteAllText(Path.Combine(bundle, PublicLinks.PolicyRepo, "config.json"), "bad");
        var result = new RolesInstaller(tree.Root, bundle, () => true).Apply([TargetApp.Claude, TargetApp.Codex], DivisionStartMode.Auto);
        Assert.Equal(0, result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.Single(result.Errors);
        Assert.Empty(Directory.GetFileSystemEntries(tree.FilePath(".claude/skills")));
        Assert.False(Directory.Exists(tree.FilePath(".codex")));
    }

    private static string MakeBundle(ServiceFiles tree)
    {
        var bundle = tree.FilePath("skills");
        foreach (var skill in new[] { PublicLinks.PolicyRepo, PublicLinks.PolicyNimbalystRepo })
        {
            var directory = Directory.CreateDirectory(Path.Combine(bundle, skill)).FullName;
            File.WriteAllText(Path.Combine(directory, "config.json"), "{\r\n  \"start\": \"ask\",\r\n  \"providers\": {}\r\n}\r\n");
            File.WriteAllText(Path.Combine(directory, "LICENSE"), "fixture");
        }
        return bundle;
    }

    [Fact]
    public void RowsOpenDirectlyAndOnlyRecordArrowsExpand()
    {
        PresentationTests.Sta(() =>
        {
            var panel = FeedbackPanel(false);
            Conversation? opened = null;
            panel.OpenConversation = conversation => opened = conversation;
            panel.Render();
            var rows = GuideFixture.Laid(panel).OfType<Button>().Where(b => b.DataContext is Conversation && b.Parent is Grid).ToArray();
            var ordered = rows.Where(b => AutomationProperties.GetName(b).Length > 0 && b.Content is Grid).ToArray();
            Assert.Equal(5, ordered.Length);
            Assert.Equal(ConversationStatus.Waiting, ((Conversation)ordered[0].DataContext).Status);
            Assert.Equal(ConversationStatus.Completed, ((Conversation)ordered[1].DataContext).Status);
            var running = ordered.Single(b => ((Conversation)b.DataContext).Status == ConversationStatus.Running);
            running.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(ConversationStatus.Running, opened?.Status);
            Assert.Null(panel.State.Expanded);
            Assert.IsType<Button>(running.Tag).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(opened?.Key, panel.State.Expanded);
            Assert.Contains(Loc.Get("division.seeAll"), GuideFixture.Texts(panel));
            Assert.Null(ordered.Single(b => ((Conversation)b.DataContext).Status == ConversationStatus.Idle).Tag);
        });
    }

    [Fact]
    public void RenderFeedbackPagesAndPanelInBothLanguagesAndFourThemes()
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
                    var suffix = $"{(english ? "en" : "zh")}-{palette.Id}";
                    var host = new FakeGuideHost { Detected = GuideFixture.Facts(login: false), Current = new PanelSettings(Theme: palette.Id) { GuideSeen = false } };
                    var guide = new GuideView(host);
                    foreach (var page in GuideFlow.Main.Concat([GuidePage.DivisionIntro, GuidePage.Division, GuidePage.Settings, GuidePage.About]))
                    {
                        guide.Show(page);
                        Stage6dTests.NoCutOff(guide, suffix + " " + page);
                        Save(suffix + "-" + page.ToString().ToLowerInvariant(), guide);
                    }
                    guide.Show(GuidePage.Division);
                    GuideFixture.Invoke(guide, "ChooseStart", DivisionStartMode.Auto);
                    guide.HandleKey(Key.Enter);
                    Save(suffix + "-roles-installed", guide);
                    host.RoleResult = new(0, 0, [Loc.Format("roles.badConfig", ".claude")], false);
                    GuideFixture.Invoke(guide, "ChooseStart", DivisionStartMode.Ask);
                    guide.HandleKey(Key.Enter);
                    Save(suffix + "-roles-failed", guide);

                    var panel = FeedbackPanel(english);
                    Save(suffix + "-panel", panel);
                    panel.State.Toggle(panel.Conversations.Single(c => c.Status == ConversationStatus.Running).Key);
                    Save(suffix + "-panel-records", panel);
                    panel.State.Collapsed = true;
                    Save(suffix + "-panel-collapsed", panel);
                }
            }
            finally { Motion.Override = null; Loc.Choose(old); Theme.Apply("green"); }
        });
    }

    private static PanelView FeedbackPanel(bool english)
    {
        var panel = english ? FixtureEn.Panel() : Fixture.Panel();
        panel.Conversations = panel.Conversations.Where(c => c.Key != "Claude:policy").ToImmutableArray();
        return panel;
    }

    private static void Save(string title, FrameworkElement view) => PresentationTests.Save(title, view, "feedback1");
}
