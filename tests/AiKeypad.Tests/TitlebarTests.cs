using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class TitlebarTests
{
    [Theory]
    [InlineData(false, "detailed")]
    [InlineData(false, "collapsed")]
    [InlineData(false, "projects")]
    [InlineData(true, "detailed")]
    [InlineData(true, "collapsed")]
    [InlineData(true, "projects")]
    public void TitlebarNamesAndLayoutInEveryView(bool english, string mode) => OnSta(english, () =>
    {
        var panel = CreatePanel(english, mode);
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, PanelView.ShellWidth);
        PresentationTests.Layout(root);
        var tree = PresentationTests.Tree(root).ToArray();
        var minimize = NamedButton(tree, english ? "Minimize to taskbar" : "最小化到任务栏");
        var close = NamedButton(tree, english ? "Close AI Keypad" : "关闭小键盘");
        var gear = NamedButton(tree, Loc.Get("settings.title"));
        var refresh = NamedButton(tree, english ? "Refresh usage" : "刷新额度");
        Assert.True(refresh.IsEnabled);
        foreach (var button in new[] { refresh, gear, minimize, close })
        {
            Assert.Equal(AutomationProperties.GetName(button), button.ToolTip);
            Assert.True(button.Focusable && button.IsTabStop);
            Assert.Equal(26, button.ActualWidth);
            Assert.Equal(24, button.ActualHeight);
            var icon = Assert.IsType<Viewbox>(button.Content);
            Assert.Equal(15, icon.ActualWidth);
            Assert.Same(gear.Template, button.Template);
            Assert.Same(gear.Foreground, button.Foreground);
        }
        var positions = new[] { refresh, gear, minimize, close }.Select(button => button.TranslatePoint(new(), root)).ToArray();
        Assert.True(positions[0].X < positions[1].X);
        Assert.Equal(positions[1].X - positions[0].X, positions[2].X - positions[1].X);
        for (var i = 1; i < positions.Length; i++)
            Assert.Equal(26, positions[i].X - positions[i - 1].X);
        Assert.All(positions, point => Assert.Equal(positions[0].Y, point.Y));
        var titleButtons = ((Grid)gear.Parent).Children.OfType<Button>().ToArray();
        Assert.Equal(new[] { refresh, gear, minimize, close }, titleButtons.OrderBy(button => button.TabIndex));
        var title = tree.OfType<TextBlock>().First(t => t.Text == (english ? "AI Keypad" : "AI 小键盘"));
        Assert.Equal(12, title.FontSize);
        Assert.Same(Theme.Resources["InkSecondary"], title.Foreground);
        Assert.True(title.TranslatePoint(new(), root).X < positions[0].X);
        var blank = new Point((title.TranslatePoint(new(), root).X + positions[0].X) / 2, positions[0].Y + 12);
        var hit = Assert.IsAssignableFrom<DependencyObject>(VisualTreeHelper.HitTest(root, blank)?.VisualHit);
        for (var element = hit; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            Assert.IsNotAssignableFrom<Button>(element);
            if (element is FrameworkElement framework) Assert.Null(framework.Cursor);
        }
        var screen = tree.OfType<ScrollViewer>().Single(s => s.Content is StackPanel);
        var screenSurface = Assert.IsType<SoftSurface>(screen.Parent);
        Assert.Equal(2, screenSurface.TranslatePoint(new(), root).Y - minimize.TranslatePoint(new(), root).Y - minimize.ActualHeight, 1);
    });

    [Fact]
    public void RefreshButtonDisablesWithoutVisibleQuotaApps() => OnSta(true, () =>
    {
        var panel = CreatePanel(true, "collapsed");
        panel.Apps = panel.Apps.Where(app => !app.Has(AppCapability.Quota)).ToArray();
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, PanelView.ShellWidth);
        PresentationTests.Layout(root);
        Assert.False(NamedButton(PresentationTests.Tree(root).ToArray(), "Refresh usage").IsEnabled);
    });

    [Theory]
    [InlineData("fresh", false, "Usage updated", "额度已更新")]
    [InlineData("fresh", true, "Just updated", "刚刚更新过")]
    [InlineData("stale", true, "Couldn't refresh Claude usage", "Claude 额度没刷新成功")]
    [InlineData("unavailable", false, "Couldn't refresh Claude usage. You may need to sign in again", "Claude 额度没刷新成功，可能要重新登录")]
    [InlineData("no-native-oauth", false, "Couldn't refresh Claude usage. You may need to sign in again", "Claude 额度没刷新成功，可能要重新登录")]
    public void RefreshFeedbackHasBothLanguages(string state, bool justUpdated, string english, string chinese)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(2000);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new
        {
            claude = new
            {
                five_hour = state is "fresh" or "stale" ? (int?)0 : null,
                updated_at = state == "stale" ? 100 : 2000,
                refreshStatus = state
            }
        }));
        var apps = AppCatalog.BuiltIns.Where(app => app.Id == TargetApp.Claude).ToArray();
        var result = new QuotaRefreshResult(QuotaService.Parse(json.RootElement, now), justUpdated);
        OnSta(true, () => Assert.Equal(english, result.Status(apps)));
        OnSta(false, () => Assert.Equal(chinese, result.Status(apps)));
    }

    [Fact]
    public void RefreshInProgressDisablesBothEntryPointsAndStopsMotionWhenHidden() => OnSta(false, () =>
    {
        var panel = CreatePanel(false, "detailed");
        var calls = 0;
        panel.RefreshQuota = () => { calls++; panel.RefreshingQuota = true; };
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, PanelView.ShellWidth);
        PresentationTests.Layout(root);
        var tree = PresentationTests.Tree(root).ToArray();
        var button = NamedButton(tree, "刷新额度");
        var icon = Assert.IsType<Viewbox>(button.Content);
        var rotation = Assert.IsType<RotateTransform>(icon.RenderTransform);
        var quotaCard = tree.OfType<StackPanel>().First(p => p.ToolTip is string && p.Cursor == System.Windows.Input.Cursors.Hand);

        Invoke(button);
        Assert.False(button.IsEnabled);
        Assert.Equal("正在刷新额度", AutomationProperties.GetItemStatus(button));
        Assert.True(icon.Opacity < 1);
        Assert.False(rotation.HasAnimatedProperties);
        void ClickCard() => quotaCard.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        ClickCard();
        Assert.Equal(1, calls);

        Motion.Override = true;
        panel.AnimateQuotaRefresh = true;
        Assert.True(rotation.HasAnimatedProperties);
        panel.AnimateQuotaRefresh = false;
        Assert.False(rotation.HasAnimatedProperties);
        panel.RefreshingQuota = false;
        Assert.True(button.IsEnabled);
        ClickCard();
        Assert.Equal(2, calls);
    });

    [Fact]
    public void RenderQuotaRefreshPreviews()
    {
        OnSta(false, () =>
        {
            PresentationTests.Save("zh-green-expanded", CreatePanel(false, "detailed"), "quota1");
            PresentationTests.Save("zh-green-collapsed", CreatePanel(false, "collapsed"), "quota1");
            var refreshing = CreatePanel(false, "detailed");
            refreshing.RefreshingQuota = true;
            PresentationTests.Save("zh-green-refreshing", refreshing, "quota1");
        });
        OnSta(true, () =>
        {
            Theme.Apply("graphite");
            PresentationTests.Save("en-graphite-expanded", CreatePanel(true, "detailed"), "quota1");
        });
    }

    [Fact]
    public void IconicBoundsNeverReplaceTheLastGoodPosition()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("position.json");
        var previous = new PixelRect(-540, 90, 364, 410);
        File.WriteAllText(path, """{"X":-540,"Y":90,"future":1}""");
        Assert.True(PositionStore.Save(new(-32000, -32000, 160, 28), previous, path));
        Assert.Equal("""{"X":-540,"Y":90,"future":1}""", File.ReadAllText(path));
        Assert.True(PositionStore.Save(previous with { Left = -480 }, previous, path));
        Assert.Contains("-480", File.ReadAllText(path));
    }

    [Fact]
    public void TitleCommandsMinimizeRestoreAndUseTheExitCallback() => OnSta(false, () =>
    {
        var window = new Window { Topmost = true, ShowInTaskbar = false, ShowActivated = false, Left = 120, Top = 80 };
        var state = new PanelWindowState(window);
        var panel = CreatePanel(false, "detailed");
        panel.State.Toggle(Fixture.Conversations[0].Key);
        var saved = 0;
        var exited = 0;
        panel.Minimize = () => state.Minimize(() => saved++);
        panel.ClosePanel = () => exited++;
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, PanelView.ShellWidth);
        PresentationTests.Layout(root);
        var tree = PresentationTests.Tree(root).ToArray();
        Invoke(NamedButton(tree, "最小化到任务栏"));
        Assert.True(state.Minimized && window.ShowInTaskbar && state.KeepReading);
        Assert.False(state.Presented);
        Assert.Equal(1, saved);

        state.Toggle(state.Restore);
        Assert.Equal(WindowState.Normal, window.WindowState);
        Assert.False(window.ShowInTaskbar);
        Assert.True(window.Topmost);
        Assert.False(window.ShowActivated);
        Assert.Equal((120d, 80d), (window.Left, window.Top));
        Assert.Equal(Fixture.Conversations[0].Key, panel.State.Expanded);

        state.Minimize(() => saved++);
        window.WindowState = WindowState.Normal; // A restore initiated by the shell arrives as a window state change.
        state.SyncTaskbar();
        Assert.False(window.ShowInTaskbar);
        Invoke(NamedButton(tree, "关闭小键盘"));
        Assert.Equal(1, exited);
        window.Close();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondInstanceRequestsPanelEvenWithStartupLauncherOff(bool startup)
    {
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedSettings = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcherCalls = 0;
        var scope = Guid.NewGuid().ToString("N");
        var listener = App.CreateStartupListener(new StartupEnvironment(),
            () => { checkedSettings.TrySetResult(); return Task.FromResult<PanelSettings?>(new(AskOnStartup: false)); },
            () => { Interlocked.Increment(ref launcherCalls); return Task.CompletedTask; },
            () => { restored.TrySetResult(); return Task.CompletedTask; });
        // Keep mutex acquisition and release on the same thread while the registration consumes the signal.
        PresentationTests.Sta(() =>
        {
            using var first = new SingleInstance(scope);
            first.Listen(() => restored.TrySetResult(), listener);
            using var second = new SingleInstance(scope, startup);
            Assert.False(second.IsFirst);
            Assert.True(restored.Task.Wait(TimeSpan.FromSeconds(3)));
            if (startup) Assert.True(checkedSettings.Task.Wait(TimeSpan.FromSeconds(3)));
        });
        await restored.Task;
        Assert.Equal(0, Volatile.Read(ref launcherCalls));
    }

    [Theory]
    [InlineData("detailed")]
    [InlineData("collapsed")]
    [InlineData("projects")]
    public void TitlebarFitsWithinTheWorkArea(string mode) => OnSta(false, () =>
    {
        const double workHeight = 200;
        var panel = CreatePanel(false, mode);
        panel.ScreenMaximumHeight = PanelView.ScreenHeight(workHeight);
        panel.Render();
        var root = PresentationTests.RenderRoot(panel, PanelView.ShellWidth);
        PresentationTests.Layout(root);
        Assert.InRange(root.ActualHeight, 1, workHeight);
        var screen = PresentationTests.Tree(root).OfType<ScrollViewer>().Single(s => s.Content is StackPanel);
        Assert.True(screen.ActualHeight > 0);
    });

    [Fact]
    public void RenderTitlebarInBothLanguagesAndFourPalettes()
    {
        foreach (var english in new[] { false, true })
            OnSta(english, () =>
            {
                foreach (var mode in new[] { "detailed", "collapsed", "projects" })
                    PresentationTests.Save(mode + (english ? "-en" : "-zh"), CreatePanel(english, mode), "titlebar");
                if (english) return;
                foreach (var palette in Theme.Palettes)
                {
                    Theme.Apply(palette.Id);
                    var hover = Theme.Resources["TitleHover"].ToString()!;
                    Assert.True(Theme.Contrast(Theme.Resources["InkSecondary"].ToString()!, hover) >= 3, palette.Id);
                    PresentationTests.Save("detailed-" + palette.Id, CreatePanel(false, "detailed"), "titlebar");
                }
            });
    }

    [Fact]
    public void RenderPanelAndOptionalNimbalystInBothLanguagesAndFourPalettes()
    {
        foreach (var english in new[] { false, true })
            OnSta(english, () =>
            {
                var language = english ? "en" : "zh";
                var all = GuideFixture.Facts();
                var withoutNimbalyst = new GuideFacts([.. all.Apps.Where(a => a.App.Id != TargetApp.Nimbalyst)]);
                foreach (var palette in Theme.Palettes)
                {
                    Theme.Apply(palette.Id);
                    var prefix = language + "-" + palette.Id;
                    const string folder = "answer1-fix3";
                    PresentationTests.Save(prefix + "-panel-expanded", CreatePanel(english, "detailed"), folder);
                    PresentationTests.Save(prefix + "-panel-collapsed", CreatePanel(english, "collapsed"), folder);
                    PresentationTests.Save(prefix + "-guide-all", new GuideView(new FakeGuideHost { Detected = all }), folder);
                    var guide = new GuideView(new FakeGuideHost { Detected = withoutNimbalyst });
                    var tree = GuideFixture.Laid(guide);
                    var body = tree.OfType<SoftSurface>().Single(s => s.Child is Grid grid && AutomationProperties.GetName(grid) == guide.Heading);
                    var recheck = NamedButton(tree.ToArray(), Loc.Get("guide.btn.recheck"));
                    var bottom = recheck.TranslatePoint(new(0, recheck.ActualHeight), body).Y;
                    Assert.InRange(bottom, 0, body.ActualHeight - body.Padding.Bottom - 3.9);
                    AssertGuideCardText(guide, prefix);
                    var withoutCodex = new GuideFacts([.. all.Apps.Where(a => a.App.Id != TargetApp.Codex)]);
                    AssertGuideCardText(new GuideView(new FakeGuideHost { Detected = withoutCodex }), prefix);
                    PresentationTests.Save(prefix + "-guide-no-nimbalyst", guide, folder);
                }
            });
    }

    private static void AssertGuideCardText(GuideView guide, string scenario)
    {
        var root = (Border)PresentationTests.RenderRoot(guide, guide.Width + 22);
        try
        {
            PresentationTests.Layout(root);
            var cards = PresentationTests.Tree(root).OfType<Border>()
                .Where(b => b.CornerRadius == new CornerRadius(16) &&
                    b.Background is LinearGradientBrush &&
                    PresentationTests.Tree(b).OfType<TextBlock>().Any(t =>
                        t.Text == Loc.Get("guide.apps.found") || t.Text == Loc.Get("guide.apps.missing") ||
                        t.Text == Loc.Get("guide.apps.nimbalyst.get"))).ToArray();
            Assert.Equal(3, cards.Length);
            foreach (var card in cards)
            {
                var background = Assert.IsType<LinearGradientBrush>(card.Background);
                var labels = PresentationTests.Tree(card).OfType<TextBlock>().Where(t => t.Text.Length > 0).ToArray();
                Assert.Equal(3, labels.Length);
                foreach (var label in labels)
                {
                    var foreground = Assert.IsType<SolidColorBrush>(label.Foreground);
                    if (label.Text == Loc.Get("guide.apps.found") || label.Text == Loc.Get("guide.apps.missing"))
                        Assert.Same(Theme.Resources["InkSecondary"], foreground);
                    Assert.All(background.GradientStops, stop =>
                        Assert.True(Theme.Contrast(foreground.Color.ToString(), stop.Color.ToString()) >= 4.5,
                            $"{scenario}: {label.Text}, {foreground.Color} over {stop.Color}"));
                }
            }
        }
        finally { root.Child = null; }
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private sealed class StartupEnvironment : IStartupEnvironment
    {
        public bool ExplorerReady => true;
        public bool ForegroundIsFullscreen => false;
    }



    private static Button NamedButton(DependencyObject[] tree, string name) =>
        Assert.Single(tree.OfType<Button>(), b => AutomationProperties.GetName(b) == name);

    private static PanelView CreatePanel(bool english, string mode)
    {
        var panel = english ? FixtureEn.Panel() : Fixture.Panel();
        if (mode == "collapsed") panel.State.Collapsed = true;
        if (mode == "projects") panel.State.ToggleProjects();
        return panel;
    }

    private static void OnSta(bool english, Action action) => PresentationTests.Sta(() =>
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        Motion.Override = false;
        Loc.Choose(english ? UiLanguage.English : UiLanguage.Chinese);
        Theme.Apply("green");
        try { action(); }
        finally
        {
            Theme.Apply("green");
            Loc.Choose(UiLanguage.Chinese);
            Motion.Override = null;
        }
    });
}
