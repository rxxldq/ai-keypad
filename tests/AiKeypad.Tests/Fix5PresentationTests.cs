using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Fix5PresentationTests
{
    [Fact]
    public void LauncherRepaintsLateQuotaWithoutChangingTheDraftAndSkipsHiddenUpdates()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.FromUnixTimeSeconds(2000);
        var runner = new UnexpectedRefresh();
        var quota = new QuotaService(files.FilePath("snapshot.json"), runner, () => now);
        PresentationTests.Sta(() =>
        {
            // Show only an off-screen fixture; Present would activate the launcher and load conversations.
            var window = new LauncherWindow(null!, null!, quota, null!, null!)
            {
                Left = -20000, Top = -20000, ShowActivated = false
            };
            try
            {
                var view = PresentationTests.Tree((Grid)window.Content).OfType<LauncherView>().Single();
                view.Results = Fixture.Recommendations;
                view.NewProject = true;
                view.State.Selection = 1;
                view.State.Composing = true;
                view.Input.Text = "输入草稿";
                view.Input.Select(1, 2);
                view.NameBox.Text = "项目草稿";
                view.FolderBox.Text = files.Root;
                view.Render();
                window.Show();
                Assert.Contains(Labels(view), label => label.Text == "剩 –");
                var selectedTitle = Labels(view).Single(label => label.Text == view.Results[1].Title);

                var first = PublishQuota(quota, files, 38);
                FlushUi(window);
                Assert.Contains(Labels(view), label => label.Text == "剩 62%");
                Assert.Same(first, view.Quotas);
                Assert.Contains(selectedTitle, Labels(view));
                Assert.Equal(1, view.State.Selection);
                Assert.True(view.State.Composing);
                Assert.Equal("输入草稿", view.Input.Text);
                Assert.Equal((1, 2), (view.Input.SelectionStart, view.Input.SelectionLength));
                Assert.True(view.NewProject);
                Assert.Equal("项目草稿", view.NameBox.Text);
                Assert.Equal(files.Root, view.FolderBox.Text);

                PublishQuota(quota, files, 27);
                window.Hide(); // Also cover a notification already queued on the UI thread.
                FlushUi(window);
                Assert.Same(first, view.Quotas);
                PublishQuota(quota, files, 16);
                FlushUi(window);
                Assert.Same(first, view.Quotas);
                Assert.Contains(Labels(view), label => label.Text == "剩 62%");
                Assert.Equal(0, runner.Calls);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void TitleRowsCollapseWhitespaceInTextAndAccessibilityWhilePlanDetailsKeepLineBreaks()
    {
        PresentationTests.Sta(() =>
        {
            const string raw = "标题\r\n\n\t  后半段";
            const string flat = "标题 后半段";
            var project = Fixture.Projects[0] with { Name = "项目 " + raw };
            var conversation = Fixture.Conversations[0] with { Title = "对话 " + raw, ProjectId = project.Id, App = project.App };
            var recommendation = Fixture.Recommendations[0] with { Title = "继续「" + conversation.Title + "」", Conversation = conversation };
            var launcher = new LauncherView { Results = [recommendation] };
            launcher.Render();
            AssertSingleLine(launcher, "继续「对话 " + flat + "」");
            Assert.Contains("打开 继续「对话 " + flat + "」", Names(launcher));
            Assert.Equal(recommendation.Title, launcher.Results[0].Title);

            var group = Fixture.Groups[0] with
            {
                Key = conversation.Key, Title = "任务 " + raw, ManagerWhat = "管理 " + raw,
                Assignments = [Fixture.Groups[0].Assignments[0] with { What = "分工 " + raw }],
                PlanSteps = [new("计划详情\n保留换行", WorkStatus.Doing)], PlanTotal = 1
            };
            var panel = new PanelView { Conversations = [conversation], Recent = [conversation], Projects = [project], Groups = [group] };
            panel.State.Toggle(conversation.Key);
            panel.Render();
            Layout(panel);
            // An expanded chat shows its whole title, on up to three lines.
            Assert.Equal(TextWrapping.Wrap, Assert.Single(Labels(panel), label => label.Text == "对话 " + flat).TextWrapping);
            AssertSingleLine(panel, "分工 " + flat);
            Assert.Contains(Names(panel), name => name.StartsWith("对话 " + flat + " "));

            panel.State.ToggleProjects();
            panel.State.ToggleProject(project.Key);
            panel.Render();
            Layout(panel);
            AssertSingleLine(panel, "项目 " + flat);
            // It waits for an answer, so it stands above the projects and is not repeated inside one.
            AssertSingleLine(panel, "对话 " + flat);
            Assert.Single(Names(panel), name => name.StartsWith("对话 " + flat + " "));
            Assert.Contains(Names(panel), name => name.StartsWith("项目 " + flat + " "));
            Assert.Equal("对话 " + raw, panel.Recent[0].Title);
            Assert.Equal("项目 " + raw, panel.Projects[0].Name);

            var work = new WorkView { Groups = [group] };
            work.Render();
            Layout(work);
            AssertSingleLine(work, "任务 " + flat);
            work.Detail = true;
            work.Render();
            Layout(work);
            AssertSingleLine(work, "任务 " + flat);
            // Tasks may use a second line on the detail page; their line breaks are still gone.
            foreach (var what in new[] { "管理 " + flat, "分工 " + flat })
                Assert.Equal(TextTrimming.CharacterEllipsis, Assert.Single(Labels(work), label => label.Text == what).TextTrimming);
            var plan = Assert.Single(Labels(work), label => label.Text == "计划详情\n保留换行");
            Assert.Equal(TextWrapping.Wrap, plan.TextWrapping);
            Assert.Equal("任务 " + raw, work.Groups[0].Title);
        });
    }

    private static IEnumerable<TextBlock> Labels(DependencyObject root) => PresentationTests.Tree(root).OfType<TextBlock>();
    private static IEnumerable<string> Names(DependencyObject root) => PresentationTests.Tree(root).Select(AutomationProperties.GetName);

    private static void AssertSingleLine(DependencyObject root, string expected)
    {
        var title = Assert.Single(Labels(root), label => label.Text == expected);
        Assert.Equal(TextWrapping.NoWrap, title.TextWrapping);
        Assert.Equal(TextTrimming.CharacterEllipsis, title.TextTrimming);
    }

    private static void Layout(FrameworkElement view)
    {
        view.Measure(new Size(view.Width, double.PositiveInfinity));
        view.Arrange(new Rect(0, 0, view.Width, view.DesiredSize.Height));
        view.UpdateLayout();
    }

    private static void FlushUi(Window window)
    {
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    private static QuotaSnapshot PublishQuota(QuotaService service, ServiceFiles files, int used)
    {
        var path = files.FilePath("snapshot.json");
        var previousWrite = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.UtcNow;
        files.Json("snapshot.json", new { claude = new { five_hour = used, updated_at = 2000, resets = new { five_hour = 5600 + used } } });
        File.SetLastWriteTimeUtc(path, previousWrite.AddSeconds(2));
        return service.ReadAsync().GetAwaiter().GetResult();
    }

    private sealed class UnexpectedRefresh : IQuotaRefreshRunner
    {
        internal int Calls;
        public Task<bool> RunAsync(bool manual, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(false);
        }
    }
}
