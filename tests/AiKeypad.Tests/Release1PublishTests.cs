using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace AiKeypad.Tests;

// Release 1, part B: what the public repository shows and how it is checked before upload.
internal static class RepoFiles
{
    internal static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null && !File.Exists(Path.Combine(d.FullName, "build.ps1"))) d = d.Parent; return d!.FullName;
    }
    internal static string Text(string relative) => File.ReadAllText(Path.Combine(Root(), relative.Replace('/', Path.DirectorySeparatorChar)));
    internal static string[] PublicList() => File.ReadAllLines(Path.Combine(Root(), "scripts", "public-files.txt")).Where(l => l.Trim().Length > 0).ToArray();
    internal static IEnumerable<string> GalleryNames(string language) =>
        new[] { "list", "progress", "approval", "newchat", "guide" }.Select(view => $"shot-{view}-{language}");
}

public sealed class Release1CheckScriptTests
{
    private static (int Code, string Output) Check(string folder, params string[] extra)
    {
        var info = new System.Diagnostics.ProcessStartInfo("powershell", "-NoProfile -ExecutionPolicy Bypass -File \"" + Path.Combine(RepoFiles.Root(), "scripts", "release-check.ps1") + "\" -Path \"" + folder + "\" " + string.Join(' ', extra))
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var process = System.Diagnostics.Process.Start(info)!; var text = process.StandardOutput.ReadToEnd(); process.WaitForExit(); return (process.ExitCode, text);
    }
    private static string List(ServiceFiles files, params string[] words) => files.Json("words.json", new { internalDocumentNames = words });

    [Fact]
    public void TheCheckerReadsItselfLikeEveryOtherFile()
    {
        using var files = new ServiceFiles(); Directory.CreateDirectory(files.FilePath("scripts"));
        File.WriteAllText(files.FilePath("scripts/release-check.ps1"), "# see " + "C" + ":\\Work\\notes.txt\n");
        var result = Check(files.Root); Assert.True(result.Code != 0 && result.Output.Contains("scripts/release-check.ps1"), result.Output);
        File.Copy(Path.Combine(RepoFiles.Root(), "scripts", "release-check.ps1"), files.FilePath("scripts/release-check.ps1"), true);
        var own = Check(files.Root); Assert.True(own.Code == 0, own.Output);
    }
    [Fact]
    public void InternalNamesComeFromALocalListAndAreCheckedWhenItIsGiven()
    {
        using var files = new ServiceFiles(); var tree = Directory.CreateDirectory(files.FilePath("tree")).FullName; File.WriteAllText(Path.Combine(tree, "a.md"), "nothing private here\n");
        var word = "zz" + "-internal-doc"; var list = List(files, word);
        var clean = Check(tree, "-WordList", "\"" + list + "\""); Assert.True(clean.Code == 0, clean.Output); Assert.Contains("internal-name list: used", clean.Output);
        File.WriteAllText(Path.Combine(tree, "b.md"), "from " + word.ToUpperInvariant() + " notes\n");
        var bad = Check(tree, "-WordList", "\"" + list + "\""); Assert.True(bad.Code != 0 && bad.Output.Contains("b.md") && bad.Output.Contains("internal document name"), bad.Output);
    }
    [Fact]
    public void WithoutTheListTheCheckIsSkippedAloudAndRequiringItFails()
    {
        using var files = new ServiceFiles(); File.WriteAllText(files.FilePath("a.md"), "nothing private here\n");
        var missing = files.FilePath("absent.json");
        var skipped = Check(files.Root, "-WordList", "\"" + missing + "\""); Assert.True(skipped.Code == 0, skipped.Output); Assert.Contains("internal-name list: skipped", skipped.Output);
        var required = Check(files.Root, "-WordList", "\"" + missing + "\"", "-RequireWordList"); Assert.True(required.Code != 0, required.Output);
    }
    [Fact]
    public void ARealLocalListFindsNothingInThePublicFilesAndFailsOnAPlantedWord()
    {
        var local = Path.Combine(RepoFiles.Root(), "scripts", "release-check.local.json");
        if (!File.Exists(local)) return;   // a clone of the public repository has no such file
        using var files = new ServiceFiles();
        foreach (var relative in RepoFiles.PublicList().Where(p => !p.EndsWith(".png") && !p.EndsWith(".ico")))
        {
            var target = files.FilePath(relative); Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(Path.Combine(RepoFiles.Root(), relative), target);
        }
        var clean = Check(files.Root, "-WordList", "\"" + local + "\"", "-RequireWordList"); Assert.True(clean.Code == 0, clean.Output); Assert.Contains("internal-name list: used", clean.Output);
        var first = JsonDocument.Parse(File.ReadAllText(local)).RootElement.GetProperty("internalDocumentNames")[0].GetString()!;
        var sample = Regex.Replace(first, @"\\[bdsw]|[\\^$.|?*+()\[\]{}]", "").Trim(); Assert.True(sample.Length > 2, "the first word of the local list must be plain text");
        File.WriteAllText(files.FilePath("planted.md"), "see " + sample + " here\n");
        var bad = Check(files.Root, "-WordList", "\"" + local + "\"", "-RequireWordList"); Assert.True(bad.Code != 0 && bad.Output.Contains("planted.md"), bad.Output);
    }
}

public sealed class Release1PublicFilesTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public void GalleryImagesAreListedForPublicExport(string language)
    {
        var listed = RepoFiles.PublicList();
        var export = RepoFiles.Text("scripts/export-public.ps1");
        foreach (var name in RepoFiles.GalleryNames(language))
        {
            var file = $"docs/images/{name}.png";
            Assert.Contains(file, listed);
            Assert.Contains($"'{file}'", export);
        }
    }

    [Fact]
    public void EverySourceAndTestFileIsListedAndNothingListedIsMissing()
    {
        var listed = RepoFiles.PublicList().ToHashSet(StringComparer.Ordinal);
        foreach (var folder in new[] { "src/AiKeypad", "tests/AiKeypad.Tests" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(RepoFiles.Root(), folder), "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(RepoFiles.Root(), file).Replace('\\', '/');
                if (relative.Split('/').Any(part => part is "bin" or "obj")) continue;
                Assert.True(listed.Contains(relative), "not in scripts/public-files.txt: " + relative);
            }
        foreach (var relative in listed) Assert.True(File.Exists(Path.Combine(RepoFiles.Root(), relative)), "listed but missing: " + relative);
        foreach (var expected in new[] { "docs/images/panel-en.png", "docs/images/panel-zh.png", ".gitattributes", "src/AiKeypad/PanelAnchor.cs", "tests/AiKeypad.Tests/Release1AnchorTests.cs", "tests/AiKeypad.Tests/Release1PublishTests.cs", "tests/AiKeypad.Tests/GeneralPerf1Tests.cs", "tests/AiKeypad.Tests/GeneralPerf2Tests.cs" })
            Assert.Contains(expected, listed);
        Assert.DoesNotContain("scripts/release-check.local.json", listed);
    }
    [Fact]
    public void TheLocalWordListIsIgnoredByGitAndTheExporterNamesImagesExplicitly()
    {
        Assert.Contains("/scripts/release-check.local.json", RepoFiles.Text(".gitignore").Replace("\r", "").Split('\n'));
        var export = RepoFiles.Text("scripts/export-public.ps1");
        Assert.Contains("docs/images/panel-en.png", export); Assert.Contains("docs/images/panel-zh.png", export); Assert.Contains(".gitattributes", export);
        Assert.DoesNotContain("docs/images/(", export); Assert.DoesNotContain("docs/images/[", export);
        Assert.Contains("-RequireWordList", export);
        var attributes = RepoFiles.Text(".gitattributes").Replace("\r", "");
        Assert.Contains("* text=auto eol=lf", attributes); Assert.Contains("*.ps1 text eol=crlf", attributes);
    }
}

[Collection("Presentation")]
public sealed class Release1LinksAndDocsTests
{
    private const string Docs = "https://github.com/rxxldq/ai-keypad#readme", Issues = "https://github.com/rxxldq/ai-keypad/issues";
    private static void Both(Action<bool> action)
    {
        foreach (var english in new[] { false, true })
        {
            if (english) Loc.Choose(UiLanguage.English, "en-US");
            try { action(english); } finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); }
        }
    }
    private static void NoCutOff(FrameworkElement view, string name, string skip)
    {
        var root = PresentationTests.RenderRoot(view, view.Width + 22); PresentationTests.Layout(root);
        foreach (var t in PresentationTests.Tree(root).OfType<TextBlock>().Where(t => t.Text.Length > 0 && t.ActualWidth > 0 && t.Text != skip))
        {
            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (t.TextWrapping == TextWrapping.NoWrap) Assert.True(t.DesiredSize.Width - t.Margin.Left - t.Margin.Right <= t.ActualWidth + .6, name + ": cut off \"" + t.Text + "\"");
        }
        ((Border)root).Child = null;
    }
    [Fact]
    public void ThePublicAddressesAreTheProjectsReadmeAndIssuesAndAreAllowedToOpen()
    {
        Assert.Equal(Docs, PublicLinks.DocsUrl); Assert.Equal(Issues, PublicLinks.IssuesUrl);
        Assert.Contains(Docs, PublicLinks.Whitelist(PublicLinks.DocsUrl, PublicLinks.IssuesUrl)); Assert.Contains(Issues, PublicLinks.Whitelist(PublicLinks.DocsUrl, PublicLinks.IssuesUrl));
        Assert.True(OpenLinks.IsAllowed(Docs)); Assert.True(OpenLinks.IsAllowed(Issues)); Assert.False(OpenLinks.IsAllowed(Docs + "x")); Assert.False(OpenLinks.IsAllowed("https://github.com/rxxldq/ai-keypad"));
        Assert.Equal(new GuideLinks(Docs, Issues), GuideLinks.Public);
    }
    [Fact]
    public void TutorialAboutAndThePromptShowTheLinesInBothLanguagesWithoutCutOffText()
    {
        PresentationTests.Sta(() => Both(english =>
        {
            Motion.Override = false;
            try
            {
                var host = new FakeGuideHost { Current = new PanelSettings(Division: true) { GuideSeen = false }, Detected = GuideFixture.Facts(login: false), Startup = true };
                var view = new GuideView(host, GuideLinks.Public, "1.0.0", "Windows 11"); var lang = english ? "en" : "zh";
                view.Show(GuidePage.Apps); NoCutOff(view, lang + " apps", view.PromptText);
                view.Show(GuidePage.Place); NoCutOff(view, lang + " place", view.PromptText);
                view.Show(GuidePage.About); var about = GuideFixture.Texts(view);
                Assert.Contains(Loc.Get("guide.about.feedback"), about);
                Assert.Contains(GuideFixture.Laid(view).OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<System.Windows.Documents.Hyperlink>()),
                    link => link.Inlines.OfType<System.Windows.Documents.Run>().Any(run => run.Text == Loc.Get("guide.about.license")));
                NoCutOff(view, lang + " about", view.PromptText);
                view.Show(GuidePage.About); GuideFixture.Invoke(view, "ShowPrompt", GuidePrompt.Kind.Setup);
                Assert.Contains(Docs, view.PromptText); NoCutOff(view, lang + " prompt", view.PromptText);
                if (english) Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", view.PromptText);
            }
            finally { Motion.Override = null; }
        }));
    }
    [Fact]
    public void EmptyAddressesStillLeaveTheirLinesOut()
    {
        PresentationTests.Sta(() =>
        {
            var host = new FakeGuideHost(); var view = new GuideView(host, new GuideLinks("", ""), "1.0.0", "Windows 11");
            view.Show(GuidePage.About); Assert.DoesNotContain(Loc.Get("guide.about.feedback"), GuideFixture.Texts(view));
            Assert.DoesNotContain("github.com/rxxldq/ai-keypad", GuidePrompt.Setup(GuideFixture.Facts(), "1.0.0", "Windows 11", ""));
        });
    }
}

public sealed class Release1ReadmeTests
{
    [Theory]
    [InlineData("README.md", "en", "## Screenshots", "## First-time setup")]
    [InlineData("README.zh-CN.md", "zh", "## 截图", "## 第一次使用")]
    public void ReadmesShowTheirOwnGalleryInTwoColumnsBeforeSetup(string file, string language, string heading, string setup)
    {
        var readme = RepoFiles.Text(file).Replace("\r", "");
        var start = readme.IndexOf(heading + "\n", StringComparison.Ordinal);
        var end = readme.IndexOf(setup + "\n", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, file + " gallery must precede setup");
        var gallery = readme[(start + heading.Length)..end];
        var rows = gallery.Split('\n').Where(line => line.StartsWith('|')).ToArray();
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.Equal(3, row.Count(c => c == '|')));
        var links = Regex.Matches(gallery, @"!\[[^\]]+\]\(docs/images/(shot-[\w-]+)\.png\)")
            .Select(match => match.Groups[1].Value);
        Assert.Equal(RepoFiles.GalleryNames(language), links);
        Assert.DoesNotContain(language == "en" ? "-zh.png" : "-en.png", readme);
    }

    // The words each document uses for things on screen must be the words the program shows in that language.
    private static readonly (string File, string Table, string[] Names)[] Menus =
    [
        ("README.md", "en", ["Tutorial", "Exit", "Allow once", "Allow for this chat", "Always allow", "Let AI set it up", "Restore Claude status line"]),
        ("docs/quota-setup.en.md", "en", ["Show Claude usage", "Restore Claude status line", "Repair Claude usage"]),
        ("README.zh-CN.md", "zh", ["新手教程", "退出", "批准一次", "本会话允许", "始终允许", "让 AI 帮我设置", "恢复 Claude 状态栏"]),
        ("docs/quota-setup.md", "zh", ["显示 Claude 额度", "恢复 Claude 状态栏", "修复 Claude 额度"]),
    ];
    [Fact]
    public void ScreenNamesInTheDocsAreTheOnesTheProgramShows()
    {
        foreach (var (file, table, names) in Menus)
        {
            var values = JsonDocument.Parse(RepoFiles.Text("src/AiKeypad/strings-" + table + ".json")).RootElement.EnumerateObject().Select(p => p.Value.GetString()).ToHashSet();
            var text = RepoFiles.Text(file);
            foreach (var name in names) { Assert.Contains(name, values); Assert.Contains(name, text); }
        }
        var english = RepoFiles.Text("docs/quota-setup.en.md"); Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", english);
        Assert.DoesNotMatch(@"\p{IsCJKUnifiedIdeographs}", string.Join('\n', RepoFiles.Text("README.md").Split('\n').Skip(3)));
        Assert.DoesNotContain("Allow for this session", RepoFiles.Text("README.md")); Assert.DoesNotContain("Show Claude quota", english);
    }
    [Fact]
    public void ReadmesLinkTheReleaseAndTheCloneAddressAndShowTheirOwnImage()
    {
        foreach (var (file, other, own) in new[] { ("README.md", "panel-zh", "panel-en"), ("README.zh-CN.md", "panel-en", "panel-zh") })
        {
            var text = RepoFiles.Text(file).Replace("\r", ""); var top = string.Join('\n', text.Split('\n').Take(12));
            Assert.Matches(@"!\[[^\]]{8,}\]\(docs/images/" + own + @"\.png\)", top); Assert.DoesNotContain(other, text);
            Assert.Contains("https://github.com/rxxldq/ai-keypad/releases/latest", text);
            Assert.Contains("git clone https://github.com/rxxldq/ai-keypad", text);
        }
        // The start/quit section is only its bullet list: an opening sentence would repeat them.
        foreach (var (file, heading) in new[] { ("README.md", "## Start, quit"), ("README.zh-CN.md", "## 启动、退出") })
        {
            var lines = RepoFiles.Text(file).Replace("\r", "").Split('\n'); var at = Array.FindIndex(lines, l => l.StartsWith(heading));
            Assert.True(at >= 0, heading);
            var body = lines.Skip(at + 1).TakeWhile(l => !l.StartsWith("## ")).Where(l => l.Trim().Length > 0).ToArray();
            Assert.NotEmpty(body); Assert.All(body, l => Assert.StartsWith("- ", l));
        }
    }
    [Fact]
    public void BuildAndDownloadInstructionsPointToTheSameRepository()
    {
        foreach (var file in new[] { "README.md", "README.zh-CN.md", "SOURCE.md" })
            foreach (Match m in Regex.Matches(RepoFiles.Text(file), @"github\.com/rxxldq/(ai-keypad[\w./#-]*)")) Assert.Matches(@"^ai-keypad(/releases/latest|/issues|#readme)?\)?$|^ai-keypad$", m.Groups[1].Value.TrimEnd('.', ')', '`'));
    }
}

[Collection("Presentation")]
public sealed class Release1ImageTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public void TheReadmeGalleryHasFiveImagesWithTransparentCorners(string language)
    {
        RenderGallery(language);
        foreach (var name in RepoFiles.GalleryNames(language))
        {
            var file = name + ".png";
            var rendered = Path.Combine(RepoFiles.Root(), ".artifacts", "ui", "readme", file);
            Verify(rendered, "render " + name);
            var path = Path.Combine(RepoFiles.Root(), "docs", "images", file);
            if (Environment.GetEnvironmentVariable("AIKEYPAD_WRITE_README_IMAGES") == "1")
                File.Copy(rendered, path, true);
            Assert.True(File.Exists(path), "missing gallery image: " + name);
            Verify(path, "published " + name);
        }
    }

    // Invented content only: nothing here comes from a real conversation.
    private static class Sample
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.Now;
        private static WorkPerson Person(string model, string effort) => new(WorkDivision.ModelName(model), model, true, effort);
        private static WorkAssignment Task(string key, string model, string what, string role, string status, int minutes) =>
            new(key, Person(model, "medium"), what, role, status, Now.AddMinutes(-minutes), status == WorkStatus.Done ? Now : null, WorkLink.Confirmed, "");
        internal static PanelView Panel(bool english)
        {
            string[] t = english
                ? ["New pricing page", "Weekly report", "Plan team event", "Tidy budget sheet", "Meeting summary", "Gather the figures", "Write the summary", "Check the numbers", "Send for review", "Plan and check", "Collect the figures", "Check the draft"]
                : ["更新价格页面", "周报草稿", "筹备团队活动", "整理预算表格", "总结会议记录", "收集数据", "写出摘要", "核对数字", "发给同事看", "规划和验收", "汇总数据", "检查草稿"];
            ImmutableArray<Conversation> conversations = [
                new(TargetApp.Codex, "pricing", t[0], ConversationStatus.Waiting, Now), new(TargetApp.Claude, "report", t[1], ConversationStatus.Running, Now),
                new(TargetApp.Nimbalyst, "event", t[2], ConversationStatus.Idle, Now), new(TargetApp.Claude, "budget", t[3], ConversationStatus.Running, Now),
                new(TargetApp.Codex, "notes", t[4], ConversationStatus.Completed, Now)];
            ImmutableArray<WorkGroup> groups = [
                new("Claude:report", t[1], "", "", "Claude", Person("claude-opus-5-5", "medium"), WorkStatus.Active, Now.AddMinutes(-24), Now,
                    [new(t[5], WorkStatus.Done), new(t[6], WorkStatus.Doing), new(t[7], WorkStatus.Todo), new(t[8], WorkStatus.Todo)], 1, 4,
                    [Task("figures", "gpt-6.1-sol", t[10], WorkStatus.RoleImplementation, WorkStatus.Done, 12), Task("check", "claude-sonnet-5-5", t[11], WorkStatus.RoleReview, WorkStatus.Active, 5)]) { ManagerWhat = t[9] }];
            var panel = new PanelView { Conversations = conversations, Recent = conversations, Groups = groups, Quotas = new([new(TargetApp.Claude, 62, 38, null, null, Now, false, 0), new(TargetApp.Codex, 86, 54, null, null, Now, false, 0)], null), Target = new(1, TargetApp.Claude) };
            return panel;
        }
    }
    private static string Render(bool english)
    {
        string path = "";
        PresentationTests.Sta(() =>
        {
            Motion.Override = false; if (english) Loc.Choose(UiLanguage.English, "en-US");
            try
            {
                var name = english ? "panel-en" : "panel-zh";
                var panel = Sample.Panel(english);
                panel.Render();
                var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
                PresentationTests.Layout(root);
                panel.State.Toggle("Claude:report");
                panel.Render();
                PresentationTests.Layout(root);
                PresentationTests.SaveRendered(name, root, "readme");
                path = Path.Combine(RepoFiles.Root(), ".artifacts", "ui", "readme", name + ".png");
            }
            finally { Loc.Choose(UiLanguage.Chinese, "zh-CN"); Motion.Override = null; }
        });
        return path;
    }

    private static void RenderGallery(string language) => PresentationTests.Sta(() =>
    {
        var english = language == "en";
        var previousLanguage = Loc.Choice;
        var previousTheme = Theme.Current.Id;
        var previousMotion = Motion.Override;
        Motion.Override = false;
        Loc.Choose(english ? UiLanguage.English : UiLanguage.Chinese);
        Theme.Apply("green");
        try
        {
            var panel = Sample.Panel(english);
            panel.Groups = [panel.Groups[0] with { Assignments = [] }];
            panel.Render();
            var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
            PresentationTests.Layout(root);
            Save("list", root);

            ToggleDetails("Claude:report");
            Save("progress", root);

            ToggleDetails("Claude:report");
            panel.Target = new(1, TargetApp.Codex);
            panel.ForegroundHandle = () => 1;
            panel.VerifyApproval = (_, _, _) => Task.FromResult(true);
            panel.Render();
            PresentationTests.Layout(root);
            ToggleDetails("Codex:pricing");
            var options = PresentationTests.Tree(root).OfType<Button>().Where(button => button.Tag is KeyAction).ToArray();
            Assert.Equal(4, options.Length);
            Assert.All(options, button => Assert.True(button.IsEnabled));
            Save("approval", root);

            ToggleDetails("Codex:pricing");
            panel.Target = new(1, TargetApp.Claude);
            panel.Render();
            var menuRoot = Answer3Tests.RenderNewChatOverlay(panel, root);
            var apps = PresentationTests.Tree(panel.NewChatMenuContent!).OfType<TextBlock>().Select(text => text.Text);
            Assert.Equal(new[] { "Claude", "Codex", "Nimbalyst" }, apps);
            Save("newchat", menuRoot);
            panel.CloseNewChatMenu();

            var guide = new GuideView(new FakeGuideHost { Detected = GuideFixture.Facts() }, GuideLinks.Public, "1.0.0", "Windows 11");
            guide.Show(GuidePage.HowTo);
            PresentationTests.Save($"shot-guide-{language}", guide, "readme");

            void ToggleDetails(string key)
            {
                var row = PresentationTests.Tree(panel).OfType<Button>()
                    .Single(button => button.DataContext is Conversation chat && chat.Key == key && button.Tag is Button);
                ((Button)row.Tag).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PresentationTests.Layout(root);
            }
        }
        finally
        {
            Loc.Choose(previousLanguage);
            Theme.Apply(previousTheme);
            Motion.Override = previousMotion;
        }

        void Save(string view, FrameworkElement visual) =>
            PresentationTests.SaveRendered($"shot-{view}-{language}", visual, "readme");
    });

    private static BitmapSource Decode(string path)
    {
        using var stream = File.OpenRead(path); var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        return new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0);
    }
    private static void Verify(string path, string label)
    {
        PresentationTests.Sta(() => Check(Decode(path), label));
    }
    private static void Check(BitmapSource image, string label)
    {
        Assert.True(image.PixelWidth >= 640 && image.PixelHeight >= 700, label + " size " + image.PixelWidth + "x" + image.PixelHeight);
        Assert.Equal(192, Math.Round(image.DpiX));
        var pixels = new byte[4]; foreach (var (x, y) in new[] { (0, 0), (image.PixelWidth - 1, 0), (0, image.PixelHeight - 1), (image.PixelWidth - 1, image.PixelHeight - 1) })
        { image.CopyPixels(new Int32Rect(x, y, 1, 1), pixels, 4, 0); Assert.True(pixels[3] == 0, label + ": corner " + x + "," + y + " is not transparent"); }
        image.CopyPixels(new Int32Rect(image.PixelWidth / 2, image.PixelHeight / 2, 1, 1), pixels, 4, 0); Assert.Equal(255, pixels[3]);
    }
    [Fact]
    public void TheProgramRendersTheReadmeImagesFromSampleDataWithTransparentCorners()
    {
        foreach (var english in new[] { true, false })
        {
            var rendered = Render(english); var name = english ? "panel-en.png" : "panel-zh.png"; Verify(rendered, "render " + name);
            Verify(Path.Combine(RepoFiles.Root(), "docs", "images", name), "committed " + name);
        }
    }
}
