using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Answer3Tests
{
    [Theory]
    [InlineData(3)]
    [InlineData(2)]
    [InlineData(1)]
    [InlineData(0)]
    public void NewChatListsOnlyAvailableAppsAndWorksWithoutATarget(int count) => PresentationTests.Sta(() =>
    {
        var view = Panel(count);
        var opened = new List<TargetApp>();
        var button = NewChatButton(view);
        Assert.Equal(count != 0, button.IsEnabled);
        Assert.Equal(Loc.IsChinese ? "新对话，选择应用" : "New chat, choose an app", AutomationProperties.GetName(button));
        view.OpenNewChat = app => { opened.Add(app); return Task.CompletedTask; };
        if (count == 0) return;
        Click(button);
        if (count == 1)
        {
            Assert.Equal(new[] { TargetApp.Claude }, opened);
            Assert.Null(Menu(view));
        }
        else
        {
            Assert.Equal(new[] { "Claude", "Codex", "Nimbalyst" }.Take(count), Rows(view).Select(AutomationProperties.GetName));
            Assert.Empty(opened);
        }
    });

    [Fact]
    public void ReopeningAndClosingTheMenuDoesNotOpenAChat() => PresentationTests.Sta(() =>
    {
        var view = Panel(3);
        nint foreground = 1;
        view.ForegroundHandle = () => foreground;
        var button = NewChatButton(view);
        var requests = 0;
        view.OpenNewChat = _ => { requests++; return Task.CompletedTask; };
        Click(button);
        Assert.NotNull(Menu(view));
        Click(button);
        Assert.Null(Menu(view));
        Click(button);
        view.HandleNewChatKey(Key.Escape);
        Assert.Null(Menu(view));
        Click(button);
        foreground = 2;
        view.NewChatForegroundChanged();
        Assert.Null(Menu(view));
        Assert.Equal(0, requests);
    });

    [Fact]
    public void AQuickSecondClickDoesNotOpenAnotherChat() => PresentationTests.Sta(() =>
    {
        var view = Panel(1);
        var opened = new List<TargetApp>();
        view.OpenNewChat = app => { opened.Add(app); return Task.CompletedTask; };
        var button = NewChatButton(view);
        Click(button);
        Click(button);
        Assert.Equal(new[] { TargetApp.Claude }, opened);
    });

    [Theory]
    [InlineData(0, "claude://code/new?q=", false)]
    [InlineData(1, "codex://new?prompt=", false)]
    [InlineData(1, "codex://new?prompt=", true)]
    public void ChoiceOpensOnlyItsEmptyLinkOnceAndShowsLinkFailure(int choice, string link, bool fail) => PresentationTests.Sta(() =>
    {
        var view = Panel(3);
        var desktop = new FakeDesktop(fail);
        var open = new OpenActionService(desktop);
        var input = new FakeInput();
        var foreground = new FakeForeground();
        var runner = new ActionRunner(foreground, input, new NoButtons(), Labels.Defaults(), log: _ => { });
        view.OpenNewChat = async app =>
            view.Notice = (await MainWindow.OpenNewChatAsync(app, open, desktop, foreground, runner, default))!;
        Click(NewChatButton(view));
        var row = Rows(view)[choice];
        Click(row);
        Click(row);
        Assert.Null(Menu(view));
        Assert.Equal(new[] { link }, desktop.Links);
        Assert.Empty(input.Packets);
        Assert.Equal(0, desktop.FocusCalls);
        Assert.Equal(Loc.Get(fail ? "open.newFailed" : "open.newOpened"), view.Notice);
    });

    [Fact]
    public void UpDownAndEnterChooseAnApp() => PresentationTests.Sta(() =>
    {
        var view = Panel(3);
        var opened = new List<TargetApp>();
        view.OpenNewChat = app => { opened.Add(app); return Task.CompletedTask; };
        Click(NewChatButton(view));
        view.HandleNewChatKey(Key.Down);
        view.HandleNewChatKey(Key.Down);
        view.HandleNewChatKey(Key.Up);
        view.HandleNewChatKey(Key.Enter);
        Assert.Equal(new[] { TargetApp.Codex }, opened);
        Assert.Null(Menu(view));
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task NimbalystSendsItsShortcutOnlyAfterWindowConfirmation(bool switched, bool confirmed)
    {
        var foreground = new FakeForeground();
        var desktop = new FakeDesktop(false)
        {
            Focus = () =>
            {
                if (confirmed) foreground.Current = new(2, TargetApp.Nimbalyst);
                return switched;
            }
        };
        var input = new FakeInput();
        var runner = new ActionRunner(foreground, input, new NoButtons(), Labels.Defaults(), log: _ => { });
        var status = await MainWindow.OpenNewChatAsync(TargetApp.Nimbalyst, new(desktop), desktop, foreground, runner, default);
        Assert.Equal(1, desktop.FocusCalls);
        Assert.Empty(desktop.Links);
        Assert.Equal(confirmed ? new (ushort, bool)[] { (17, false), (78, false), (78, true), (17, true) } : [], input.Packets);
        if (!confirmed) Assert.Equal(Loc.Get("open.noNimWindow"), status);
    }

    [Fact]
    public void RenderNewChatMenusInBothLanguagesAndFourPalettes() => PresentationTests.Sta(() =>
    {
        Motion.Override = false;
        try
        {
            foreach (var (language, prefix) in new[] { (UiLanguage.Chinese, "zh"), (UiLanguage.English, "en") })
            foreach (var palette in Theme.Palettes)
            foreach (var count in new[] { 2, 3 })
            {
                Loc.Choose(language);
                Theme.Apply(palette.Id);
                var view = Panel(count);
                var panel = PresentationTests.RenderRoot(view, view.Width + 22);
                var root = RenderNewChatOverlay(view, panel);
                var menu = Assert.IsAssignableFrom<Border>(Menu(view));
                var rows = Rows(view);
                Assert.All(rows, row => Assert.Equal(34, row.Height));
                var menuColors = Assert.IsType<LinearGradientBrush>(menu.Background).GradientStops.Select(stop => stop.Color);
                foreach (var row in rows)
                {
                    var label = Assert.Single(PresentationTests.Tree(row).OfType<TextBlock>());
                    var ink = Assert.IsType<SolidColorBrush>(label.Foreground).Color;
                    var fill = Assert.IsType<SolidColorBrush>(row.Background).Color;
                    foreach (var color in fill.A == 0 ? menuColors : [fill])
                        Assert.True(Theme.Contrast(ink.ToString(), color.ToString()) >= 4.5);
                    var width = label.ActualWidth;
                    label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.True(label.DesiredSize.Width <= width + .6);
                }
                PresentationTests.SaveRendered($"{prefix}-{palette.Id}-{count}-apps", root, "answer3");
                view.CloseNewChatMenu();
            }
        }
        finally
        {
            Loc.Choose(UiLanguage.Chinese);
            Theme.Apply("green");
            Motion.Override = null;
        }
    });

    internal static Grid RenderNewChatOverlay(PanelView view, FrameworkElement panel)
    {
        var canvas = new Canvas { Width = panel.Width };
        var root = new Grid { Width = panel.Width };
        root.Children.Add(panel);
        root.Children.Add(canvas);
        PresentationTests.Layout(root);
        var trigger = NewChatButton(view);
        Click(trigger);
        var menu = Assert.IsAssignableFrom<Border>(Menu(view));
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var anchor = trigger.TranslatePoint(new Point(), root);
        Canvas.SetLeft(menu, Math.Min(anchor.X, root.Width - menu.DesiredSize.Width));
        Canvas.SetTop(menu, anchor.Y - menu.DesiredSize.Height);
        canvas.Children.Add(menu);
        PresentationTests.Layout(root);
        return root;
    }

    internal static PanelView Panel(int count)
    {
        var view = Fixture.Panel();
        view.Target = default;
        view.Apps = AppCatalog.BuiltIns.Take(count).Reverse().ToArray();
        view.Conversations = [.. view.Conversations.Where(c => view.Apps.Any(app => app.Id == c.App))];
        view.Render();
        return view;
    }

    internal static Button NewChatButton(PanelView view) => Assert.Single(
        LogicalTreeHelper.GetChildren(view).OfType<Grid>().SelectMany(g => g.Children.OfType<Button>()),
        b => AutomationProperties.GetName(b).StartsWith(Loc.Get("button.newChat"), StringComparison.Ordinal));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static Border? Menu(PanelView view) => view.NewChatMenuContent;
    private static Button[] Rows(PanelView view) =>
        ((Panel)Assert.IsAssignableFrom<Border>(Menu(view)).Child).Children.OfType<Button>().ToArray();

    private sealed class FakeForeground : IForeground
    {
        internal Target Current = new(1, TargetApp.None);
        public Target Read() => Current;
    }

    private sealed class FakeInput : IInput
    {
        internal List<(ushort, bool)> Packets { get; } = [];
        public bool ModifiersHeld() => false;
        public bool Send(ushort key, bool up) { Packets.Add((key, up)); return true; }
    }

    private sealed class NoButtons : IButtons
    {
        public IReadOnlyList<ButtonInfo> Query(nint window) => throw new InvalidOperationException();
        public Action? PrepareInvoke(ButtonInfo button) => throw new InvalidOperationException();
    }

    private sealed class FakeDesktop(bool fail) : IDesktopActions
    {
        internal List<string> Links { get; } = [];
        internal Func<bool>? Focus { get; init; }
        internal int FocusCalls { get; private set; }
        public Task OpenLinkAsync(string link)
        {
            Links.Add(link);
            return fail ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
        }
        public Task CopyTextAsync(string text) => throw new InvalidOperationException();
        public Task<bool> FocusExistingAsync(TargetApp app)
        {
            Assert.Equal(TargetApp.Nimbalyst, app);
            FocusCalls++;
            return Task.FromResult(Focus!());
        }
    }
}
