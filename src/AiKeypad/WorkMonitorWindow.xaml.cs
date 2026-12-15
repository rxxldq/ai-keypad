using System.Windows;
using System.Windows.Input;

namespace AiKeypad;

internal partial class WorkMonitorWindow : Window
{
    private readonly SharedWork _shared;
    private readonly bool _owns;
    private readonly MainWindow? _panel;
    private readonly WorkView _view = new();
    private readonly WorkMode _mode;
    internal double BodyOpacity => _view.Scroll.Opacity;
    internal double HeadingOpacity => _view.Children.Count > 0 ? _view.Children[0].Opacity : 1;
    internal string? SelectedKey { get => _view.SelectedKey; set => _view.SelectedKey = value; }
    internal WorkMonitorWindow() : this(new SharedWork(new(WorkMonitorPaths.Default)), null, true) { }
    internal WorkMonitorWindow(WorkMonitorService service) : this(new SharedWork(service), null, true) { }
    internal WorkMonitorWindow(SharedWork shared, MainWindow? panel, bool owns = false)
    {
        InitializeComponent(); Title = Loc.Get("work.title"); Theme.Attach(this); _shared = shared; _panel = panel; _owns = owns;
        _mode = new(panel?.Settings.WorkDetail ?? false); _view.Detail = _mode.Detail;
        _view.Switch = detail => SetDetail(detail, true); _view.Close = Hide; _view.Open = key => panel?.OpenConversationKey(key);
        ContentHost.Children.Add(new SoftSurface(_view, "Shell", 32, new Thickness(11)));
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Hide(); e.Handled = true; } };
        MouseLeftButtonDown += (_, e) =>
        {
            var current = e.OriginalSource as DependencyObject;
            while (current is not null) { if (current is System.Windows.Controls.Primitives.ButtonBase or System.Windows.Controls.Primitives.Thumb || current is FrameworkElement { Cursor: not null }) return; current = System.Windows.Media.VisualTreeHelper.GetParent(current); }
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        };
        IsVisibleChanged += (_, _) => { _shared.SetMonitor(IsVisible); if (IsVisible) { Render(); Motion.Fade(this); } };
        _shared.Changed += Updated;
        Closed += (_, _) => { _shared.Changed -= Updated; _shared.SetMonitor(false); if (_owns) Safe.Fire(async () => await _shared.DisposeAsync().AsTask()); };
        Render();
    }
    internal void LanguageChanged() { Render(); }
    private void Updated() => _ = Dispatcher.BeginInvoke(() => { if (IsVisible) Render(); });
    // Beside the panel the window follows the data: one executor per task reads as progress, a second executor brings the roles view back.
    private void Render()
    {
        var groups = _panel is null ? _shared.Groups : _shared.Named(_panel.RecentConversations);
        _view.Groups = groups;
        if (_panel is not null)
        {
            _view.Progress = !WorkModeRules.HasDivision(groups);
            _view.ShowHint = _view.Progress && _panel.ShowSkillHint;
            _view.OpenHint = () => _panel.ShowGuide(false, GuidePage.Division);
        }
        Title = Loc.Get(_view.Progress ? "work.progress.title" : "work.title");
        var before = Width; _view.Render(WorkArea().Height * .85); Width = _view.Width + 22;
        // A window left of the panel keeps its right edge when it changes width, so it does not jump toward the panel.
        if (IsVisible && _panel is not null && !double.IsNaN(before) && Math.Abs(before - Width) > .5 && Left + before <= _panel.Left) Left += before - Width;
    }
    private Rect WorkArea() => _panel?.WorkArea() ?? SystemParameters.WorkArea;
    internal void Present(string? key = null)
    {
        SelectedKey = key; _mode.Open(key is not null); _view.Detail = _mode.Detail;
        Render(); if (!IsVisible) Show(); Position(); Activate();
        if (key is not null) _ = Dispatcher.BeginInvoke(() => _view.Render(WorkArea().Height * .85));
    }
    private void Position()
    {
        Measure(new Size(Width, double.PositiveInfinity));
        var p = WindowPlacement.Beside(_panel?.Left ?? Left, _panel?.Top ?? Top, _panel?.Width ?? 364, Width, DesiredSize.Height, WorkArea()); Left = p.Left; Top = p.Top;
    }
    internal void SetDetail(bool detail, bool remember)
    {
        _mode.Select(detail);
        if (remember && _panel is not null) _panel.SaveSettings(_panel.Settings with { WorkDetail = detail });
        // Only the body fades; the title bar (title, switch, close) stays put and single.
        Motion.FadeSwap(_view.Scroll, () =>
        {
            var right = Left + Width; var left = Left; var onLeft = _panel is null || right <= _panel.Left;
            _view.Detail = detail; Render(); Left = onLeft ? right - Width : left;
            Measure(new Size(Width, double.PositiveInfinity));
            var work = WorkArea(); Left = Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - Width)); Top = Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - DesiredSize.Height));
        });
    }
}
