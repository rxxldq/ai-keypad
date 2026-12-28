using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;

namespace AiKeypad;

internal sealed class WorkView : StackPanel
{
    internal bool Detail { get; set; }
    // Progress mode: every task has one executor, so there is nothing to divide; the window shows names, times and full plans.
    internal bool Progress { get; set; }
    // The reminder line at the foot of the progress window (never had a division, no method installed, not dismissed).
    internal bool ShowHint { get; set; }
    internal Action? OpenHint { get; set; }
    internal string? SelectedKey { get; set; }
    internal ImmutableArray<WorkGroup> Groups { get; set; } = [];
    internal Action<bool>? Switch { get; set; }
    internal Action? Close { get; set; }
    internal Action? Resized { get; set; }
    internal Action<string>? Open { get; set; }
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;
    internal const int MaxShown = 6;
    internal const double DetailWidth = 820, DetailWidthWithoutPlan = 640;
    private const double TaskLine = 20;
    private readonly HashSet<string> _unfolded = [];
    // Which tasks are open on the detail page. Set once when the page opens; after that only the user changes it.
    private readonly Dictionary<string, bool> _open = [];
    private bool _settled;
    private readonly Dictionary<string, Button> _headers = [];
    private readonly Dictionary<string, double> _bars = [];
    // A fresh look at the page: the chosen task open, or everything still at work when none was chosen.
    internal void Select(string? key)
    {
        SelectedKey = key; _open.Clear(); _settled = false;
        _restoreOffset = -1; Scroll.ScrollToTop();
    }
    private void Settle(WorkGroup[] owned)
    {
        if (_settled || owned.Length == 0) return;
        _settled = true;
        foreach (var g in owned)
            if (!_open.ContainsKey(g.Key) && (SelectedKey is null ? WorkStatus.IsLive(g.Status) : g.Key == SelectedKey)) _open[g.Key] = true;
        if (_open.Count == 0) _open[owned[0].Key] = true;
    }
    // A refresh redraws the page; only a changed number moves the bar.
    private FrameworkElement PlanBar(WorkGroup g)
    {
        var fraction = (double)g.PlanDone / g.PlanTotal;
        var bar = SoftUi.Bar(fraction, fromFraction: _bars.GetValueOrDefault(g.Key, fraction));
        _bars[g.Key] = fraction;
        return bar;
    }
    private double _maximumHeight = 1000;
    private static bool HasPlan(WorkGroup g) => g.PlanTotal > 0;
    internal readonly ScrollViewer Scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Dictionary<string, FrameworkElement> _sections = [];
    private double _restoreOffset = -1;
    // A new body would start at the top; the old offset is put back once the new content has been laid out.
    private void KeepScroll()
    {
        var offset = Scroll.VerticalOffset;
        if (offset <= 0 && _restoreOffset < 0) return;
        if (offset > 0) _restoreOffset = offset;
        Scroll.LayoutUpdated -= RestoreScroll; Scroll.LayoutUpdated += RestoreScroll;
    }
    private void RestoreScroll(object? sender, EventArgs e)
    {
        if (Scroll.ExtentHeight <= 0 || Scroll.ViewportHeight <= 0) return;
        var target = _restoreOffset; _restoreOffset = -1; Scroll.LayoutUpdated -= RestoreScroll;
        if (target > 0) Scroll.ScrollToVerticalOffset(target);
    }
    internal void Render(double maximumHeight = 1000)
    {
        KeepScroll();
        var focused = _headers.FirstOrDefault(h => h.Value.IsKeyboardFocused).Key;
        _maximumHeight = maximumHeight; Children.Clear(); _sections.Clear(); _headers.Clear();
        if (Progress) { RenderProgress(maximumHeight); return; }
        // Without any plan the right-hand column is empty, so the detail window is narrower.
        Width = !Detail ? 430 : Groups.Any(g => !g.IsUnassigned && HasPlan(g)) ? DetailWidth : DetailWidthWithoutPlan;
        var titleWidth = Loc.IsChinese ? 88 : 124;
        var title = SoftUi.Text(Loc.Get("work.title"), 15, "Ink", true);
        var count = SoftUi.Text(Loc.Format("work.count", Groups.Count(g => !g.IsUnassigned && WorkStatus.IsLive(g.Status))), 12.5, "InkSecondary"); count.Margin = new(12, 0, 0, 0);
        var heading = SoftUi.Columns([titleWidth, -1, Loc.IsChinese ? 108 : 132, 38], title, count, Segments(), SoftUi.Round("no", Loc.Get("round.close"), () => Close?.Invoke())); heading.Margin = new(11, 2, 4, 10); heading.Height = 30;
        if (!Detail) { heading.ColumnDefinitions[0].Width = new(titleWidth); heading.ColumnDefinitions[1].Width = new(1, GridUnitType.Star); }
        Children.Add(heading);
        var stack = new StackPanel(); var owned = Groups.Where(g => !g.IsUnassigned).OrderBy(g => Detail ? g.Key == SelectedKey ? 0 : 1 : g.Status == WorkStatus.Waiting ? 0 : 1).ToArray();
        if (owned.Length == 0) { var empty = SoftUi.Text(Loc.Get("work.empty"), 13, "Secondary"); empty.Margin = new(22, 28, 22, 28); stack.Children.Add(empty); }
        if (Detail) Settle(owned);
        foreach (var group in owned)
        {
            var section = Detail ? Detailed(group) : Brief(group);
            if (stack.Children.Count > 0) stack.Children.Add(SoftUi.Line(right: 0));
            _sections[group.Key] = section; stack.Children.Add(section);
        }
        if (Detail && Groups.Any(g => g.IsUnassigned))
        {
            var heading2 = SoftUi.Text(Loc.Get("work.unassigned"), 14, "Text", true); heading2.Margin = new(22, 18, 22, 8); stack.Children.Add(heading2);
            foreach (var group in Groups.Where(g => g.IsUnassigned)) foreach (var a in group.Assignments)
                // Same side padding as the groups above (22 DIP).
                stack.Children.Add(new Border { Padding = new(22, 0, 22, 0), Child = Assignment(a.Who, a.What, a.Role, a.Status, a.StartedAt, a.EndedAt, a.DispatchedAt, false, a.Link, true, Clock()) });
        }
        Scroll.Content = new SoftSurface(stack); Scroll.MaxHeight = Math.Max(80, maximumHeight - 64); Children.Add(Scroll);
        Loaded -= Locate; Loaded += Locate;
        if (focused is not null && _headers.TryGetValue(focused, out var header)) { UpdateLayout(); header.Focus(); }
    }
    private void RenderProgress(double maximumHeight)
    {
        Width = GuideView.ShellWidth - 22;
        var owned = Groups.Where(g => !g.IsUnassigned).OrderBy(g => g.Status == WorkStatus.Waiting ? 0 : 1).ToArray();
        var title = SoftUi.Text(Loc.Get("work.progress.title"), 15, "Ink", true);
        var count = SoftUi.Text(Loc.Format("work.count", owned.Count(g => WorkStatus.IsLive(g.Status))), 12.5, "InkSecondary"); count.Margin = new(12, 0, 0, 0);
        var heading = SoftUi.Columns([0, -1, 38], title, count, SoftUi.Round("no", Loc.Get("round.close"), () => Close?.Invoke()));
        heading.ColumnDefinitions[0].Width = GridLength.Auto; heading.Margin = new(11, 2, 4, 10); heading.Height = 30; Children.Add(heading);
        var stack = new StackPanel();
        if (owned.Length == 0) { var empty = SoftUi.Text(Loc.Get("work.empty"), 13, "Secondary"); empty.Margin = new(22, 28, 22, 28); stack.Children.Add(empty); }
        foreach (var group in owned)
        {
            if (stack.Children.Count > 0) stack.Children.Add(SoftUi.Line(right: 0));
            var section = Solo(group); _sections[group.Key] = section; stack.Children.Add(section);
        }
        Scroll.Content = new SoftSurface(stack); Scroll.MaxHeight = Math.Max(80, maximumHeight - 64 - (ShowHint ? 36 : 0)); Children.Add(Scroll);
        if (ShowHint) Children.Add(Hint());
    }
    private UIElement Hint()
    {
        var link = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        link.Children.Add(SoftUi.Text(Loc.Get("work.progress.hintLink"), 12.5, "Accent", true));
        var chevron = SoftUi.Icon("more", 13, "Accent"); chevron.Margin = new(3, 0, 0, 0); link.Children.Add(chevron);
        var button = SoftUi.Row(link); button.Click += (_, _) => OpenHint?.Invoke();
        System.Windows.Automation.AutomationProperties.SetName(button, UiText.Safe(Loc.Get("work.progress.hint") + " " + Loc.Get("work.progress.hintLink")));
        var row = SoftUi.Columns([-1, 0], SoftUi.Text(Loc.Get("work.progress.hint"), 12.5, "InkSecondary"), button);
        row.ColumnDefinitions[1].Width = GridLength.Auto; row.Margin = new(9, 12, 4, 3); return row;
    }
    // The app follows the title; when a long time leaves little room, the title gives way.
    private static Grid NameLine(UIElement title, UIElement app)
    {
        var line = SoftUi.Columns([-1, 0], title, app); line.ColumnDefinitions[1].Width = GridLength.Auto;
        line.HorizontalAlignment = HorizontalAlignment.Left; return line;
    }
    // One task: name, app and time, then its whole plan; without a plan one plain line.
    private FrameworkElement Solo(WorkGroup g)
    {
        var now = Clock(); var waiting = g.Status == WorkStatus.Waiting;
        var title = SoftUi.Title(GroupTitle(g), 15, "Text", true); title.ToolTip = UiText.Safe(GroupTitle(g)); title.MaxWidth = Loc.IsChinese ? 170 : 150;
        var app = SoftUi.Text(AppLabel(g.App), 12, "Secondary"); app.Margin = new(8, 0, 0, 0);
        var name = NameLine(title, app);
        var duration = g.StartedAt is not { } started ? "" : g.Status == WorkStatus.Active ? WorkText.Elapsed(started, now) : g.Status is WorkStatus.Done or WorkStatus.Failed or WorkStatus.Aborted && g.Activity > started ? WorkText.Took(started, g.Activity) : "";
        UIElement state = waiting ? new SoftSurface(SoftUi.Text(Loc.Get("state.waiting"), 12, "PrimaryText", true), "Primary", 9, new Thickness(9, 2, 9, 2)) { HorizontalAlignment = HorizontalAlignment.Right, BorderThickness = new(0) } : SoftUi.RightText(duration, 12.5, "Accent");
        var header = SoftUi.Columns([-1, 0], name, state); header.ColumnDefinitions[1].Width = GridLength.Auto;
        var body = SoftUi.Stack(header);
        if (g.PlanTotal > 0)
        {
            var steps = new StackPanel { Margin = new(0, 8, 0, 0) };
            foreach (var step in g.PlanSteps)
            {
                var doing = step.Status == WorkStatus.Doing;
                var icon = step.Status == WorkStatus.Done ? "ok" : doing ? "run" : "wait";
                var text = SoftUi.Text(step.Text, 13, doing ? "Text" : "Secondary", doing); text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None; text.VerticalAlignment = VerticalAlignment.Center;
                var row = SoftUi.Columns([14, 9, -1], SoftUi.Icon(icon, 14, doing ? "Accent" : "Secondary"), new Border(), text); row.MinHeight = 25; steps.Children.Add(row);
            }
            body.Children.Add(steps);
        }
        else
        {
            var plain = SoftUi.Text(g.Status is WorkStatus.Active or WorkStatus.Waiting ? Loc.Get("work.progress.noPlan") : WorkStatus.Label(g.Status), 12.5, "Secondary"); plain.Margin = new(0, 4, 0, 0); body.Children.Add(plain);
        }
        return new Border { Child = body, Padding = new(18, 15, 18, 14) };
    }
    private void Locate(object? sender, RoutedEventArgs e) { if (SelectedKey is not null && _sections.TryGetValue(SelectedKey, out var section)) section.BringIntoView(); }
    private UIElement Segments()
    {
        var brief = SoftUi.Button(Loc.Get("work.brief"), action: () => Switch?.Invoke(false), height: 25); var detail = SoftUi.Button(Loc.Get("work.detailed"), action: () => Switch?.Invoke(true), height: 25);
        if (Loc.IsChinese) brief.Width = detail.Width = 51; else { brief.Width = 52; detail.Width = 70; } if (Detail) brief.Background = null; else detail.Background = null;
        return new SoftSurface(SoftUi.Columns(Loc.IsChinese ? [-1, -1] : [52, 70], brief, detail), "Slot", 13, new Thickness(3));
    }
    private static string BriefState(WorkGroup g, int ongoing, string? active) => g.Status switch
    {
        WorkStatus.Waiting => active is null ? Loc.Get("work.needsApproval") : Loc.Format("work.needsApprovalWith", active),
        WorkStatus.Active => ongoing > 0 ? (active is null ? Loc.Format("work.ongoing", ongoing) : Loc.Format("work.ongoingNow", ongoing, active)) : active is null ? Loc.Get("state.active") : Loc.Format("work.nowDoing", active),
        _ => WorkStatus.Label(g.Status)
    };
    private static string BriefIcon(string status) => status switch { WorkStatus.Waiting => "hand", WorkStatus.Active => "run", WorkStatus.Done => "ok", WorkStatus.Failed or WorkStatus.Aborted => "err", _ => "wait" };
    private static string GroupTitle(WorkGroup g) => g.Title.Length > 0 ? g.Title : Loc.Get("work.untitled");
    private static string AppLabel(string app) => app == WorkStatus.RouteApp ? Loc.Get("work.routeApp") : app;
    private FrameworkElement Brief(WorkGroup g)
    {
        var now = Clock(); var waiting = g.Status == WorkStatus.Waiting;
        var title = SoftUi.Title(GroupTitle(g), 14.5, "Text", true); title.ToolTip = UiText.Safe(GroupTitle(g));
        title.MaxWidth = 190; var app = SoftUi.Text(AppLabel(g.App), 12, "Secondary"); app.Margin = new(8, 0, 0, 0); var name = NameLine(title, app);
        var duration = g.StartedAt is not { } started ? "" : g.Status == WorkStatus.Active ? WorkText.Elapsed(started, now) : g.Status is WorkStatus.Done or WorkStatus.Failed or WorkStatus.Aborted && g.Activity > started ? WorkText.Took(started, g.Activity) : "";
        UIElement state = waiting ? new SoftSurface(SoftUi.Text(Loc.Get("state.waiting"), 12, "PrimaryText", true), "Primary", 9, new Thickness(9, 2, 9, 2)) { HorizontalAlignment = HorizontalAlignment.Right, BorderThickness = new(0) } : SoftUi.RightText(duration, 12.5, "Accent");
        var marker = SoftUi.Icon(BriefIcon(g.Status), 16); marker.HorizontalAlignment = HorizontalAlignment.Right;
        var header = SoftUi.Columns([18, 10, -1, 0], marker, new Border(), name, state); header.ColumnDefinitions[3].Width = GridLength.Auto;
        var active = g.PlanSteps.FirstOrDefault(p => p.Status == WorkStatus.Doing)?.Text;
        // Only executors that are really running count; the manager itself never does.
        var ongoing = g.Assignments.Count(a => a.Status == WorkStatus.Active);
        var status = BriefState(g, ongoing, active);
        var subtitle = SoftUi.Columns([-1, 40], SoftUi.Text(status, 12.5, "Secondary"), SoftUi.RightText(g.PlanTotal > 0 ? $"{g.PlanDone}/{g.PlanTotal}" : "", 13, "Secondary")); subtitle.Margin = new(28, 3, 0, 0);
        var stack = SoftUi.Stack(header, subtitle);
        if (g.PlanTotal > 0) { var bar = PlanBar(g); bar.Margin = new(28, 7, 0, 0); stack.Children.Add(bar); }
        var border = new Border { Child = stack, Padding = new(14, 13, 16, 12), Cursor = System.Windows.Input.Cursors.Hand };
        border.MouseLeftButtonUp += (_, _) => { SelectedKey = g.Key; _open[g.Key] = true; Switch?.Invoke(true); };
        if (SelectedKey == g.Key) border.SetResourceReference(Border.BackgroundProperty, "Selection"); return border;
    }
    private FrameworkElement Detailed(WorkGroup g)
    {
        var opened = _open.GetValueOrDefault(g.Key);
        var body = new StackPanel();
        body.Children.Add(Header(g, opened));
        if (opened) body.Children.Add(Contents(g));
        return new Border { Child = body };
    }
    // Same rule as the panel: the row opens and closes the task, only its button leaves for the AI app.
    private FrameworkElement Header(WorkGroup g, bool opened)
    {
        var waiting = g.Status == WorkStatus.Waiting; var live = WorkStatus.IsLive(g.Status);
        var title = SoftUi.Title(GroupTitle(g), 15, "Text", true); title.ToolTip = UiText.Safe(GroupTitle(g));
        var step = g.PlanSteps.FirstOrDefault(p => p.Status == WorkStatus.Doing)?.Text;
        var state = opened || !live ? WorkStatus.Label(g.Status) : BriefState(g, g.Assignments.Count(a => a.Status == WorkStatus.Active), step);
        var time = g.StartedAt is not { } started ? "" : g.Status == WorkStatus.Active ? WorkText.Elapsed(started, Clock()) : !live && g.Activity > started ? WorkText.Took(started, g.Activity) : "";
        var app = SoftUi.Text(AppLabel(g.App), 12, "Secondary");
        var status = SoftUi.Title(state, 12, waiting ? "Error" : live ? "Accent" : "Secondary", waiting); status.Margin = new(10, 0, 0, 0);
        var facts = SoftUi.Columns([0, -1], app, status); facts.ColumnDefinitions[0].Width = GridLength.Auto; facts.Margin = new(0, 3, 0, 0);
        var texts = SoftUi.Stack(title, facts); texts.VerticalAlignment = VerticalAlignment.Center;
        var numbers = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (HasPlan(g) && !opened) numbers.Children.Add(SoftUi.RightText($"{g.PlanDone}/{g.PlanTotal}", 13, "Text")); // Open, the plan itself says it.
        if (time.Length > 0) { var duration = SoftUi.RightText(time, 12, "Secondary"); duration.Margin = new(0, 3, 0, 0); numbers.Children.Add(duration); }
        var open = SoftUi.Button(Loc.Get("conv.open"), action: () => Open?.Invoke(g.Key), height: 28);
        open.Width = 52; open.CornerRadius = new(14); open.Margin = new(0, 0, 20, 0); open.VerticalAlignment = VerticalAlignment.Center;
        var openName = Loc.Format("conv.openNamed", AppLabel(g.App), title.Text); open.ToolTip = openName; System.Windows.Automation.AutomationProperties.SetName(open, openName);
        var cells = SoftUi.Columns([18, 12, -1, 12, 0, 16, 14], SoftUi.Icon(BriefIcon(g.Status), 16, waiting ? "Error" : live ? "Accent" : "Secondary"), new Border(), texts, new Border(), numbers, new Border(), SoftUi.Icon(opened ? "fold" : "open", 13, "Secondary"));
        cells.ColumnDefinitions[4].Width = GridLength.Auto; cells.Margin = new(20, 0, 20 + open.Width + 12, 0);
        var row = SoftUi.Row(cells); row.Focusable = true; row.Height = 66;
        var name = $"{title.Text} {AppLabel(g.App)} {state}";
        System.Windows.Automation.AutomationProperties.SetName(row, name);
        System.Windows.Automation.AutomationProperties.SetItemStatus(row, Loc.Get(opened ? "conv.expanded" : "conv.folded"));
        row.Click += (_, _) => { _open[g.Key] = !_open.GetValueOrDefault(g.Key); Render(_maximumHeight); Resized?.Invoke(); };
        _headers[g.Key] = row;
        open.HorizontalAlignment = HorizontalAlignment.Right;
        var layers = new Grid(); layers.Children.Add(row); layers.Children.Add(open); return layers;
    }
    private FrameworkElement Contents(WorkGroup g)
    {
        var now = Clock(); var left = new StackPanel();
        var finished = g.Status is WorkStatus.Done or WorkStatus.Failed or WorkStatus.Aborted;
        // The newest executors lead; the rest wait behind one fold row until asked for.
        var unfolded = _unfolded.Contains(g.Key); var folded = !unfolded && g.Assignments.Length > MaxShown;
        var shown = folded ? g.Assignments.Take(MaxShown).ToArray() : g.Assignments.ToArray();
        left.Children.Add(Assignment(g.Manager, g.ManagerWhat, WorkStatus.RoleLabel(WorkStatus.RoleManager), g.Status, g.StartedAt, finished ? g.Activity : null, null, true, WorkLink.Confirmed, g.Assignments.IsEmpty, now));
        for (var i = 0; i < shown.Length; i++) { var assignment = shown[i]; left.Children.Add(Assignment(assignment.Who, assignment.What, WorkStatus.RoleLabel(assignment.Role), assignment.Status, assignment.StartedAt, assignment.EndedAt, assignment.DispatchedAt, false, assignment.Link, i == shown.Length - 1 && g.Assignments.Length <= MaxShown, now)); }
        if (g.Assignments.Length > MaxShown) left.Children.Add(FoldRow(g, g.Assignments.Length - MaxShown, unfolded));
        UIElement body = left;
        if (HasPlan(g))
        {
            var plan = new StackPanel { Margin = new(22, 0, 0, 0) };
            var heading = SoftUi.Columns([-1, 50], SoftUi.Text(Loc.Get("work.plan"), 13, "Text", true), SoftUi.RightText($"{g.PlanDone} / {g.PlanTotal}", 12, "Secondary")); plan.Children.Add(heading);
            var bar = PlanBar(g); bar.Margin = new(0, 8, 0, 4); plan.Children.Add(bar);
            foreach (var step in g.PlanSteps)
            {
                var doing = step.Status == WorkStatus.Doing;
                var icon = SoftUi.Icon(step.Status == WorkStatus.Done ? "ok" : doing ? "run" : "wait", 14, doing ? "Accent" : "Secondary"); icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new(0, 3, 0, 0); icon.HorizontalAlignment = HorizontalAlignment.Left;
                var text = SoftUi.Text(step.Text, 13, doing ? "Text" : "Secondary", doing); text.TextWrapping = TextWrapping.Wrap; text.TextTrimming = TextTrimming.None; text.LineHeight = TaskLine;
                var row = SoftUi.Columns([24, -1], icon, text); row.Margin = new(0, 8, 0, 0); plan.Children.Add(row);
            }
            var planBorder = new Border { Child = plan, BorderThickness = new(1, 0, 0, 0) }; planBorder.SetResourceReference(Border.BorderBrushProperty, "Line");
            body = SoftUi.Columns([-1, 26, 270], left, new Border(), planBorder);
        }
        return new Border { Child = body, Padding = new(22, 6, 22, 20) };
    }
    private UIElement FoldRow(WorkGroup g, int hidden, bool unfolded)
    {
        var label = unfolded ? Loc.Get("work.collapse") : Loc.Format("work.older", hidden);
        var text = SoftUi.Text(label, 12.5, "Accent"); text.Margin = new(29, 4, 0, 4);
        var row = SoftUi.Row(text); System.Windows.Automation.AutomationProperties.SetName(row, label);
        row.Click += (_, _) => { if (!_unfolded.Add(g.Key)) _unfolded.Remove(g.Key); Render(_maximumHeight); };
        return row;
    }
    private static UIElement Assignment(WorkPerson who, string what, string role, string status, DateTimeOffset? start, DateTimeOffset? end, DateTimeOffset? dispatched, bool manager, WorkLink link, bool last, DateTimeOffset now)
    {
        var circle = new Border { Width = 12, Height = 12, CornerRadius = new(6), BorderThickness = new(1.8), VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 3, 0, 0) };
        circle.SetResourceReference(Border.BorderBrushProperty, "Accent"); if (manager) circle.SetResourceReference(Border.BackgroundProperty, "Accent");
        var marker = new Grid { Width = 22, HorizontalAlignment = HorizontalAlignment.Left };
        var line = new Border { Width = 1.4, Margin = new(0, manager ? 9 : 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        if (last) { line.VerticalAlignment = VerticalAlignment.Top; line.Height = manager ? 0 : 9; } // The line ends at the last person.
        line.SetResourceReference(Border.BackgroundProperty, "Inset"); marker.Children.Add(line); marker.Children.Add(circle);
        // A route record names the model that was asked for; it is shown by name and marked as routed, never as unknown.
        var routed = link == WorkLink.Unconfirmed && !who.Observed && who.ModelId.Length > 0;
        var model = who.Observed || routed ? who.DisplayName : Loc.Get("work.modelUnknown");
        var strength = !who.Observed ? "" : who.Effort switch { "high" => Loc.Get("effort.high"), "medium" => Loc.Get("effort.medium"), "low" => Loc.Get("effort.low"), "xhigh" => Loc.Get("effort.xhigh"), "" or WorkStatus.UnknownValue => "", _ => Loc.Format("effort.other", who.Effort) };
        var modelText = SoftUi.Text(model, 13.5, "Text", true);
        if (routed) { var tag = new System.Windows.Documents.Run(" " + Loc.Get("work.routedTag")) { FontSize = 11, FontWeight = FontWeights.Normal }; tag.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Secondary"); modelText.Inlines.Add(tag); }
        if (link == WorkLink.Inferred) { var inferred = new System.Windows.Documents.Run(" " + Loc.Get("work.inferredTag")) { FontSize = 11, FontWeight = FontWeights.Normal }; inferred.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Secondary"); modelText.Inlines.Add(inferred); }
        var modelLines = SoftUi.Stack(modelText); if (strength.Length > 0) modelLines.Children.Add(SoftUi.Text(strength, 12, "Secondary"));
        // With no task text the role takes the first line instead of leaving it blank.
        var task = SoftUi.Title(what.Length > 0 ? what : role, 13.5); task.TextWrapping = TextWrapping.Wrap; task.LineHeight = TaskLine; task.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; task.MaxHeight = 2 * TaskLine; task.ToolTip = UiText.Safe(task.Text);
        var taskLines = SoftUi.Stack(task); taskLines.Margin = new(0, 0, 14, 16);
        if (what.Length > 0 && role.Length > 0) taskLines.Children.Add(SoftUi.Text(role, 12, "Secondary"));
        var timing = end is { } finish && start is { } begin ? WorkText.Took(begin, finish) : start is { } t ? WorkText.Started(t, now) : dispatched is { } d ? Loc.Format("time.dispatchedAt", d.ToLocalTime().ToString("HH:mm")) : "";
        var state = SoftUi.Text(WorkStatus.Label(status), 12, status == WorkStatus.Waiting ? "Error" : status == WorkStatus.Active ? "Accent" : "Secondary"); state.HorizontalAlignment = HorizontalAlignment.Right;
        var time = SoftUi.Text(timing, 12, "Secondary"); time.HorizontalAlignment = HorizontalAlignment.Right;
        var right = SoftUi.Stack(state, time);
        var row = SoftUi.Columns([29, 122, -1, 0], marker, modelLines, taskLines, right); row.MinHeight = 56;
        row.ColumnDefinitions[3].Width = GridLength.Auto; row.ColumnDefinitions[3].MinWidth = 138; return row; // Grows with a long time instead of cutting it.
    }
}
