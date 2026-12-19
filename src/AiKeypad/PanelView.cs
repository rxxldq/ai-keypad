using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AiKeypad;

internal sealed class PanelView : StackPanel
{
    private const double ConversationRowInset = 10, ConversationIconWidth = 18, ConversationTitleInset = 8;
    private const double TitleHeight = 24, TitleGap = 2, CaptionInset = 7;
    private const double ActionHeight = 44, ActionTop = 10, ActionBottom = 2;
    private const double ConversationRowHeight = 40, StepLineHeight = 14, RecordsTop = 3;
    private static readonly Thickness FocusedListMargin = new(7, 6, 7, 6);
    internal static Thickness ShellPadding { get; } = new(11, 8, 11, 11);
    internal static double ScreenHeight(double workHeight) =>
        Math.Max(0, workHeight - ShellPadding.Top - ShellPadding.Bottom - TitleHeight - TitleGap - ActionHeight - ActionTop - ActionBottom);
    internal PanelPresentation State { get; } = new();
    internal ImmutableArray<Conversation> Conversations { get; set; } = [];
    internal ImmutableArray<Conversation> Recent { get; set; } = [];
    internal ImmutableArray<WorkGroup> Groups { get; set; } = [];
    internal ImmutableArray<ProjectEntry> Projects { get; set; } = [];
    internal QuotaSnapshot Quotas { get; set; } = new([], null);
    internal Target Target { get; set; }
    internal IReadOnlyList<AppDefinition> Apps { get; set; } = AppCatalog.BuiltIns;
    private AppDefinition? Describe(TargetApp app) => Apps.FirstOrDefault(a => a.Id == app);
    private string AppName(TargetApp app) => Describe(app)?.DisplayName ?? app.ToString();
    internal bool Busy { get; set; }
    internal string Notice { get; set; } = "";
    internal double ScreenMaximumHeight { get; set; } = double.PositiveInfinity;
    internal Action<Conversation>? OpenConversation { get; set; }
    internal Action<ProjectEntry>? OpenProject { get; set; }
    internal Func<TargetApp, Task>? OpenNewChat { get; set; }
    internal Func<Conversation, Target, CancellationToken, Task<bool>>? VerifyApproval { get; set; }
    internal Action<KeyAction, Conversation, Target>? RunApproval { get; set; }
    internal Action? Settings { get; set; }
    internal Func<nint>? ForegroundHandle { get; set; }
    internal Action<Action>? RunPresentation { get; set; }
    internal int? PendingCount { get; set; }
    private string? _expandedApproval;
    private Border? _approvalBody;
    private CancellationTokenSource? _approvalCheck;
    private bool _approvalCollapsed, _approvalProjects;
    private Target _approvalTarget;
    private bool _approvalBusy;
    private Grid? _actions;
    private Button? _newChatButton;
    private NewChatMenu? _newChatMenu;
    private nint? _menuForeground;
    private bool _openingChat;
    private long? _lastChatRequest;
    internal Action<string?>? Work { get; set; }
    internal Action<bool>? Launcher { get; set; }
    internal Action? RefreshQuota { get; set; }
    private bool _refreshingQuota, _animateQuotaRefresh;
    internal bool RefreshingQuota
    {
        get => _refreshingQuota;
        set { if (_refreshingQuota != value) { _refreshingQuota = value; UpdateQuotaRefreshButton(); } }
    }
    internal bool AnimateQuotaRefresh
    {
        set { if (_animateQuotaRefresh != value) { _animateQuotaRefresh = value; UpdateQuotaRefreshButton(); } }
    }
    internal bool CanRefreshQuota => Apps.Any(app => app.Has(AppCapability.Quota));
    internal Action? Minimize { get; set; }
    internal Action? ClosePanel { get; set; }
    internal Action? PresentationChanged { get; set; }
    internal Action? Resized { get; set; }
    private readonly Dictionary<string, Border> _rows = [];
    private sealed record RowState(string Title, ConversationStatus Status, bool Expanded, string StatusText, string AppName, bool HasRecords, bool HasApproval, bool Collapsed, int Language, AskKind? Kind, int Count);
    private readonly Dictionary<string, RowState> _rowStates = [];
    private sealed record ProjectRow(Button Button, string Name, string Time, bool Expanded, string AppName);
    private readonly Dictionary<string, ProjectRow> _projectRows = [];
    internal bool DivisionEnabled { get; set; } = true;
    // With the feature on but every task still handled by one executor, the panel shows plan progress instead of roles.
    internal bool ProgressMode => !WorkModeRules.HasDivision(Groups);
    private sealed record RenderState(bool Collapsed, bool Projects, bool DivisionEnabled, bool ProgressMode, string? Expanded, string? ExpandedProject,
        Target Target, bool Busy, string Notice, double MaximumHeight, int Language, string? Approval, int? PendingCount);
    private RenderState? _lastRender;
    private ImmutableArray<Conversation> _lastConversations = [], _lastRecent = [];
    private ImmutableArray<ProjectEntry> _lastProjects = [];
    private string[] _lastProjectTimes = [];
    private ImmutableArray<WorkGroup> _lastGroups = [];
    internal ReadMetrics? Metrics { get; set; }
    private SoftSurface? _surface;
    private ScrollViewer? _scroll;
    private string? _focusedKey;
    private double _listHeight, _listOffset;
    private FrameworkElement? _quotaView;
    private Grid? _titleBar;
    private TextBlock? _title;
    private Button? _refreshButton, _gearButton, _minimizeButton, _closeButton;
    private int _titleLanguage = -1;
    private QuotaSnapshot? _lastQuotas;
    private int _quotaLanguage;
    private IReadOnlyList<AppDefinition>? _lastApps, _quotaApps;
    internal PanelView()
    {
        Width = 342;
        Unloaded += (_, _) => CloseNewChatMenu();
        PreviewKeyDown += (_, e) =>
        {
            if (HandleNewChatKey(e.Key)) { e.Handled = true; return; }
            if (e.Key != Key.Escape || _focusedKey is null) return;
            e.Handled = true;
            CloseApproval();
            if (State.Expanded is { } key) State.Toggle(key);
            Render();
            PresentationChanged?.Invoke();
        };
    }
    internal void Render()
    {
        if (_expandedApproval is { } approvalKey)
        {
            var current = Conversations.FirstOrDefault(c => c.Key == approvalKey);
            if (current is null || !HasApproval(current) || _approvalCollapsed != State.Collapsed || _approvalProjects != State.Projects)
                CloseApproval();
            else if (_approvalTarget != Target || _approvalBusy != Busy) CheckApproval(current);
        }
        var recordsKey = State.Expanded;
        var recordsClosed = recordsKey is not null &&
            (State.Collapsed || !Conversations.Any(c => c.Key == recordsKey && HasRecords(c, FindGroup(c))));
        if (recordsClosed) State.Toggle(recordsKey!);
        var focusedKey = _expandedApproval ?? State.Expanded;
        var state = new RenderState(State.Collapsed, State.Projects, DivisionEnabled, ProgressMode, State.Expanded, State.ExpandedProject,
            Target, Busy, Notice, ScreenMaximumHeight, Loc.Version, _expandedApproval, State.Collapsed ? PendingCount : null);
        var now = DateTimeOffset.Now;
        var projectTimes = State.Projects && !State.Collapsed
            ? Projects.Select(p => PanelPresentation.Relative(p.LastUsed, now)).ToArray() : [];
        if (_lastRender == state && ReferenceEquals(_lastApps, Apps) && _lastConversations.SequenceEqual(Conversations)
            && (!State.Projects || _lastProjects.SequenceEqual(Projects) && _lastRecent.SequenceEqual(Recent)
                && _lastProjectTimes.SequenceEqual(projectTimes))
            && (State.Collapsed || _lastQuotas is not null && _lastQuotas.Accounts.SequenceEqual(Quotas.Accounts))
            && WorkMatches(_lastGroups, Groups, State.Expanded))
            return;
        Metrics?.Render();
        var switching = _focusedKey != focusedKey;
        if (_focusedKey is null && focusedKey is not null)
        {
            _listHeight = _surface?.ActualHeight ?? 0;
            _listOffset = _scroll?.VerticalOffset ?? 0;
        }
        var offset = _scroll?.VerticalOffset ?? 0;
        if (switching) offset = focusedKey is null ? _listOffset : 0;
        var restoreFocus = switching && IsKeyboardFocusWithin ? focusedKey ?? _focusedKey : null;
        _focusedKey = focusedKey;
        var actionsChanged = _lastRender is not { } previous || previous.Language != state.Language ||
            previous.Collapsed != state.Collapsed || previous.Projects != state.Projects ||
            previous.DivisionEnabled != state.DivisionEnabled || previous.ProgressMode != state.ProgressMode;
        if (actionsChanged || !ReferenceEquals(_lastApps, Apps)) CloseNewChatMenu();
        if (_actions is not null && actionsChanged)
        {
            Children.Remove(_actions);
            _actions = null;
        }
        _lastApps = Apps;
        _lastRender = state; _lastConversations = Conversations; _lastRecent = Recent;
        _lastProjects = Projects; _lastProjectTimes = projectTimes; _lastGroups = Groups;
        var oldPositions = _rows.Where(p => p.Value.IsArrangeValid && p.Value.IsDescendantOf(this)).ToDictionary(p => p.Key, p => p.Value.TranslatePoint(new Point(), this).Y);
        foreach (var row in _rows.Values) Detach(row);
        foreach (var row in _projectRows.Values) Detach(row.Button);
        foreach (var key in _projectRows.Keys.Where(k => !Projects.Any(p => p.Key == k)).ToArray()) _projectRows.Remove(key);
        foreach (var key in _rows.Keys.Where(k => !Conversations.Any(c => c.Key == k) && !Recent.Any(c => c.Key == k)).ToArray())
        { _rows.Remove(key); _rowStates.Remove(key); }
        var titleBar = TitleBar();
        if (Children.Count == 0) Children.Add(titleBar);
        else Children.RemoveRange(1, Children.Count - (_actions is null ? 1 : 2));
        var quota = !State.Collapsed && Apps.Any(app => app.Has(AppCapability.Quota)) ? Quota() : null;
        FrameworkElement screen;
        if (focusedKey is not null)
        {
            var conversation = Conversations.First(c => c.Key == focusedKey);
            var focused = Rows();
            AddConversation(focused, conversation);
            var selection = new Border { Child = focused, CornerRadius = new(13), Margin = FocusedListMargin };
            if (focusedKey == State.Expanded && conversation.Ask is not { Kind: not AskKind.Open })
                selection.SetResourceReference(Border.BackgroundProperty, "Selection");
            screen = Rows(quota, selection);
        }
        else
        {
            var list = BuildList(now, quota is not null);
            screen = _scroll = Scroller(quota is null ? SoftUi.Stack(list) : SoftUi.Stack(quota, list));
        }
        _surface = new SoftSurface(screen, State.Collapsed ? "GlassFlat" : "Glass") { MaxHeight = ScreenMaximumHeight };
        if (focusedKey is not null)
        {
            quota?.Measure(new Size(Width - _surface.BorderThickness.Left - _surface.BorderThickness.Right, double.PositiveInfinity));
            var minimum = (quota?.DesiredSize.Height ?? 0) + _surface.BorderThickness.Top + _surface.BorderThickness.Bottom +
                FocusedListMargin.Top + FocusedListMargin.Bottom + ConversationRowHeight + RecordsTop + 6 * StepLineHeight;
            _surface.Height = Math.Max(_listHeight, minimum);
        }
        Children.Insert(1, _surface);
        if (_actions is null) Children.Add(_actions = Actions());
        _newChatButton!.IsEnabled = Apps.Any(app => NewChatApps.Contains(app.Id));
        if (offset > 0) _scroll!.ScrollToVerticalOffset(offset);
        UpdateLayout();
        if (restoreFocus is not null && _rows.GetValueOrDefault(restoreFocus) is { } restored && restored.IsDescendantOf(this) &&
            ((Grid)restored.Child).Children[0] is Button { Tag: Button arrow }) arrow.Focus();
        if (!switching)
        {
            foreach (var row in _rows.Where(p => p.Value.IsArrangeValid && p.Value.IsDescendantOf(this) && oldPositions.ContainsKey(p.Key)))
            { var from = oldPositions[row.Key] - row.Value.TranslatePoint(new Point(), this).Y; if (Math.Abs(from) > .1) Motion.Slide(row.Value, from, 200); }
        }
        Resized?.Invoke();
        if (recordsClosed) PresentationChanged?.Invoke();
    }

    private StackPanel BuildList(DateTimeOffset now, bool hasQuota)
    {
        var list = new StackPanel { Margin = new(7, State.Collapsed ? 7 : 6, 7, State.Collapsed ? 7 : 14) };
        var waiting = Conversations.Where(c => c.Ask is not null).ToArray();
        if (State.Collapsed)
        {
            if (waiting.Length > 0)
            {
                var otherWaiting = (PendingCount ?? Conversations.Concat(Recent).DistinctBy(c => c.Key).Count(c => c.Ask is not null)) - 1;
                AddConversation(list, waiting[0], otherWaiting);
            }
            else
            {
                var count = Conversations.Count(c => c.DisplayStatus == ConversationStatus.Running);
                var text = SoftUi.Columns([18, -1], SoftUi.Icon(count > 0 ? "run" : "idle", 15), SoftUi.Text(count > 0 ? Loc.Plural("panel.runningCount", count) : Loc.Get("panel.noneRunning"), 13));
                text.Height = 40; text.Margin = new(10, 0, 10, 0); list.Children.Add(text);
            }
        }
        else if (State.Projects)
        {
            if (waiting.Length > 0) AddConversation(list, waiting[0]);
            var title = SoftUi.Text(Loc.Get("panel.recentProjects"), 12, "Secondary");
            FrameworkElement header = title;
            if (Apps.Any(app => app.Has(AppCapability.NewProject)))
            {
                var add = SoftUi.Button(Loc.Get("panel.newProject"), "plus", () => Launcher?.Invoke(true), 30);
                add.Background = null;
                foreach (var t in ((StackPanel)add.Content).Children.OfType<TextBlock>()) t.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                header = SoftUi.Columns([-1, Loc.IsChinese ? 90 : 112], title, add);
            }
            header.Margin = new(10, 0, 10, 0); list.Children.Add(header);
            var projects = PanelPresentation.Visible(Projects.Where(p => !p.IsUntitled && !p.HasMissingDirectory && (p.Path is null || p.DirectoryExists != false)).OrderByDescending(p => p.LastUsed), p => p.Key, State.ExpandedProject, waiting.Length == 0 && State.ExpandedProject is null ? 5 : 4).ToArray();
            if (projects.Length == 0) { var empty = SoftUi.Text(Loc.Get("panel.noProjects"), 13, "Secondary"); empty.Margin = new(16, 24, 16, 24); list.Children.Add(empty); }
            var between = false;
            foreach (var project in projects)
            {
                var ordinary = State.ExpandedProject != project.Key;
                if (between && ordinary) list.Children.Add(SoftUi.Line(36));
                AddProject(list, project, now);
                between = ordinary;
            }
        }
        else if (Conversations.IsEmpty)
        {
            var empty = SoftUi.Text(Loc.Get("panel.noChats"), 12, "Secondary"); empty.TextAlignment = TextAlignment.Center; empty.LineHeight = 22; empty.Margin = new(10, 26, 10, 30); list.Children.Add(empty);
        }
        else
        {
            var between = false;
            var available = ScreenMaximumHeight - (hasQuota ? 87 : 20);
            var maximum = double.IsPositiveInfinity(available) ? 5 : (int)Math.Clamp(Math.Floor(available / 41), 1, 5);
            foreach (var c in Conversations.OrderBy(c => c.Ask is not null ? 0 : c.DisplayStatus == ConversationStatus.Completed ? 1 : 2).Take(maximum))
            {
                var ordinary = c.Ask is null;
                if (between && ordinary) list.Children.Add(SoftUi.Line(36));
                AddConversation(list, c);
                between = ordinary;
            }
        }
        return list;
    }

    private static ScrollViewer Scroller(UIElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    private static Grid Rows(UIElement? header = null, UIElement? body = null)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        if (header is not null) grid.Children.Add(header);
        if (body is not null) { Grid.SetRow(body, 1); grid.Children.Add(body); }
        return grid;
    }

    internal void FocusTitleBar() => _gearButton?.Focus();

    private Grid TitleBar()
    {
        if (_titleBar is null)
        {
            _title = SoftUi.Text("", 12, "InkSecondary");
            _title.Margin = new(0, 0, 4, 0);
            AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
            _refreshButton = SoftUi.TitleButton("refresh", RequestQuotaRefresh);
            var icon = (FrameworkElement)_refreshButton.Content;
            icon.RenderTransformOrigin = new(.5, .5);
            icon.RenderTransform = new RotateTransform();
            _gearButton = SoftUi.TitleButton("gear", () => Settings?.Invoke());
            _minimizeButton = SoftUi.TitleButton("minimize", () => Minimize?.Invoke());
            _closeButton = SoftUi.TitleButton("close", () => ClosePanel?.Invoke());
            _titleBar = SoftUi.Columns([-1, 26, 26, 26, 26], _title, _refreshButton, _gearButton, _minimizeButton, _closeButton);
            _titleBar.Height = TitleHeight;
            _titleBar.Margin = new(CaptionInset, 0, 0, TitleGap);
        }
        if (_titleLanguage != Loc.Version)
        {
            _titleLanguage = Loc.Version;
            NameTitleButton(_refreshButton!, Loc.Get("quota.refresh"));
            NameTitleButton(_gearButton!, Loc.Get("settings.title"));
            NameTitleButton(_minimizeButton!, Loc.Get("titlebar.minimize"));
            NameTitleButton(_closeButton!, Loc.Get("titlebar.close"));
        }
        UpdateQuotaRefreshButton();
        var title = Notice.Length == 0 ? Loc.Get("app.name") : Notice;
        var toolTip = Notice.Length == 0 ? null : title;
        var titleBlock = _title!;
        if (AutomationProperties.GetName(titleBlock) != title || !Equals(titleBlock.ToolTip, toolTip))
        {
            titleBlock.Text = title.ReplaceLineEndings(" ");
            titleBlock.ToolTip = toolTip;
            AutomationProperties.SetName(titleBlock, title);
            if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(titleBlock)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        return _titleBar;
    }

    private void RequestQuotaRefresh()
    {
        if (CanRefreshQuota && !RefreshingQuota) RefreshQuota?.Invoke();
    }

    private void UpdateQuotaRefreshButton()
    {
        if (_refreshButton is not { Content: FrameworkElement { RenderTransform: RotateTransform rotation } icon } button) return;
        button.IsEnabled = CanRefreshQuota && !RefreshingQuota;
        AutomationProperties.SetItemStatus(button, RefreshingQuota ? Loc.Get("quota.refreshing") : "");
        var spinning = RefreshingQuota && _animateQuotaRefresh && Motion.Enabled;
        icon.Opacity = RefreshingQuota && !spinning ? .55 : 1;
        if (spinning == rotation.HasAnimatedProperties) return;
        rotation.BeginAnimation(RotateTransform.AngleProperty, spinning
            ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }

    private static void NameTitleButton(Button button, string name)
    {
        button.ToolTip = name;
        AutomationProperties.SetName(button, name);
    }
    private static void Detach(FrameworkElement element)
    {
        if (element.Parent is Panel panel) panel.Children.Remove(element);
    }

    private static Border Selected(StackPanel children)
    {
        var selected = new Border { Child = children, CornerRadius = new(13), Margin = new(0, 0, 0, 4) };
        selected.SetResourceReference(Border.BackgroundProperty, "Selection");
        return selected;
    }

    private static bool WorkMatches(ImmutableArray<WorkGroup> old, ImmutableArray<WorkGroup> next, string? expanded)
    {
        if (old == next) return true;
        return old.Select(g => (g.Key, g.PlanDone, g.PlanTotal, g.Assignments.Length)).SequenceEqual(next.Select(g => (g.Key, g.PlanDone, g.PlanTotal, g.Assignments.Length))) &&
            SameExpanded(old.FirstOrDefault(g => g.Key == expanded), next.FirstOrDefault(g => g.Key == expanded));
    }
    private static bool SameExpanded(WorkGroup? a, WorkGroup? b) => a is null || b is null ? a == b :
        a.Manager == b.Manager && a.ManagerWhat == b.ManagerWhat && a.Status == b.Status &&
        a.PlanSteps.SequenceEqual(b.PlanSteps) && a.Assignments.SequenceEqual(b.Assignments);
    private FrameworkElement Quota()
    {
        if (_quotaView is not null && _quotaLanguage == Loc.Version && ReferenceEquals(_quotaApps, Apps) && _lastQuotas is not null && Quotas.Accounts.SequenceEqual(_lastQuotas.Accounts))
        { if (_quotaView.Parent is Panel parent) parent.Children.Remove(_quotaView); return _quotaView; }
        var columns = new List<UIElement>();
        foreach (var description in Apps.Where(app => app.Has(AppCapability.Quota)))
        {
            var app = description.Id;
            var account = Quotas.Accounts.FirstOrDefault(q => q.App == app);
            if (account?.IsApi == true) { columns.Add(new Border()); continue; }
            var number = SoftUi.Text(account?.FiveHourRemaining is { } n ? $"{n:0}" : "–", 25, account?.Stale == true ? "Secondary" : "Text");
            if (account?.FiveHourRemaining is not null) number.Inlines.Add(new System.Windows.Documents.Run("%") { FontSize = 12 });
            number.TextTrimming = TextTrimming.None; number.SetResourceReference(TextBlock.FontFamilyProperty, "NumberFont"); number.HorizontalAlignment = HorizontalAlignment.Right;
            var heading = SoftUi.Columns([-1, 60], SoftUi.Text(description.DisplayName, 12, "Secondary"), number); heading.Height = 29;
            var bar = SoftUi.Bar((account?.FiveHourRemaining ?? 0) / 100, color: account?.Stale == true ? "Secondary" : "Accent", fromFraction: (_lastQuotas?.Accounts.FirstOrDefault(q => q.App == app)?.FiveHourRemaining ?? 0) / 100); bar.Margin = new(0, 6, 0, 5);
            var age = account?.FiveHourRemaining is null && account?.WeeklyRemaining is null || account?.UpdatedAt is null
                ? Loc.Get("quota.unreadable") : account.Stale && account.AgeMinutes is { } minutes ? Loc.Format("quota.age", minutes) : "";
            var weekly = account?.WeeklyRemaining is { } week
                ? Loc.Format(account.FiveHourRemaining > week && week <= 20 ? "quota.lowWeek" : "quota.week", week.ToString("0"))
                : Loc.Get("quota.weekUnknown");
            if (age.Length > 0 && account?.Stale != true) weekly = "";
            var footer = SoftUi.Columns([-1, 0], SoftUi.Text(age, 11, "Secondary"), SoftUi.RightText(weekly, 11, "Secondary"));
            footer.ColumnDefinitions[1].Width = GridLength.Auto;
            var box = SoftUi.Stack(heading, bar, footer); box.Cursor = Cursors.Hand; box.MouseLeftButtonUp += (_, e) => { e.Handled = true; RequestQuotaRefresh(); };
            box.ToolTip = Loc.Format("quota.details", account?.FiveHourRemaining?.ToString("0") ?? "?",
                account?.WeeklyRemaining?.ToString("0") ?? "?",
                account?.FiveHourResets?.ToLocalTime().ToString("M/d HH:mm") ?? Loc.Get("common.unknown"),
                account?.WeeklyResets?.ToLocalTime().ToString("M/d HH:mm") ?? Loc.Get("common.unknown"));
            columns.Add(box);
        }
        var grid = columns.Count == 1 ? SoftUi.Columns([-1], columns[0]) : SoftUi.Columns([-1, 22, -1], columns[0], new Border(), columns[1]);
        grid.Margin = new(16, 13, 16, 11);
        _lastQuotas = Quotas;
        _quotaApps = Apps; _quotaLanguage = Loc.Version;
        return _quotaView = grid;
    }
    private WorkGroup? FindGroup(Conversation c) => Groups.FirstOrDefault(g => g.Key == c.Key);

    private bool HasRecords(Conversation c, WorkGroup? group) =>
        !c.AppClosed && group is not null && (group.PlanTotal > 0 || DivisionEnabled && !group.Assignments.IsEmpty);

    private void AddConversation(Panel list, Conversation c, int otherWaiting = 0)
    {
        var ask = c.Ask;
        var waiting = ask is { Kind: not AskKind.Open };
        var approvalExpanded = _expandedApproval == c.Key;
        var group = FindGroup(c);
        var records = HasRecords(c, group);
        var expanded = records && !State.Collapsed && State.Expanded == c.Key;
        var displayStatus = c.DisplayStatus;
        var progress = group?.PlanTotal > 0 && displayStatus == ConversationStatus.Running ? $" {group.PlanDone}/{group.PlanTotal}" : "";
        var accessibleStatus = ask is not null ? Loc.Get(ask.Kind == AskKind.Approval ? "answer.needsApproval" : "answer.needsAnswer")
            : ConversationRules.FullText(displayStatus) + progress;
        var status = otherWaiting > 0 ? Loc.Format("answer.more", otherWaiting) : (ask is null && displayStatus == ConversationStatus.Idle ? "" : accessibleStatus);
        if (otherWaiting > 0) accessibleStatus += " " + status;
        var state = new RowState(c.DisplayTitle, displayStatus, expanded || approvalExpanded, status, AppName(c.App), records, HasApproval(c), State.Collapsed, Loc.Version, ask?.Kind, ask?.QuestionCount ?? 0);
        if (!_rows.TryGetValue(c.Key, out var wrapper))
        {
            var button = SoftUi.Row();
            button.Click += (_, _) => OpenConversation?.Invoke((Conversation)button.DataContext);
            Grid.SetColumnSpan(button, 2);
            _rows[c.Key] = wrapper = new Border { Child = SoftUi.Columns([-1, 0], button), CornerRadius = new(13) };
        }
        var layout = (Grid)wrapper.Child;
        var rowButton = (Button)layout.Children[0];
        rowButton.DataContext = c;
        if (_rowStates.GetValueOrDefault(c.Key) != state)
        {
            _rowStates[c.Key] = state;
            var showArrow = state.HasApproval || records && !State.Collapsed;
            var color = waiting ? "WaitText" : ask is not null ? "Error" : displayStatus switch
            {
                ConversationStatus.Error => "Error", ConversationStatus.Running => "Accent", _ => "Secondary"
            };
            var title = SoftUi.Title(state.Title, 13.5, waiting ? "WaitText" : "Text", waiting || expanded);
            title.Margin = new(ConversationTitleInset, 0, 4, 0);
            var app = SoftUi.RightText(state.AppName, 11.5, waiting ? "WaitText" : "Secondary");
            var symbol = displayStatus switch
            {
                ConversationStatus.Waiting => "hand", ConversationStatus.Running => "run",
                ConversationStatus.Completed => "ok", ConversationStatus.Error => "err", _ => "idle"
            };
            if (waiting) app.FontWeight = FontWeights.Bold;
            var statusLabel = SoftUi.RightText(status, 11.5, color);
            statusLabel.Margin = new(status.Length == 0 ? 0 : 8, 0, 0, 0);
            var cells = SoftUi.Columns([ask is null ? ConversationIconWidth : 20, -1, 0, 0],
                ask is null ? SoftUi.Icon(symbol, 15, color) : AskBadge(ask), title, app, statusLabel);
            cells.ColumnDefinitions[2].Width = GridLength.Auto;
            cells.ColumnDefinitions[3].Width = GridLength.Auto;
            cells.Margin = new(ConversationRowInset, 0, ConversationRowInset + (showArrow ? 33 : 0), 0);
            rowButton.Content = cells; rowButton.Height = ConversationRowHeight;
            var accessible = $"{title.Text} {state.AppName} {accessibleStatus}";
            rowButton.ToolTip = accessible;
            AutomationProperties.SetName(rowButton, accessible);
            if (layout.Children.Count > 1) layout.Children.RemoveAt(1);
            layout.ColumnDefinitions[1].Width = new(showArrow ? 33 : 0);
            rowButton.Tag = null;
            if (showArrow)
            {
                var name = Loc.Format(state.HasApproval ? "approval.respond" : "division.showRecords", title.Text);
                var arrow = SoftUi.Row(new Border
                {
                    Background = Brushes.White, BorderThickness = new(.7), CornerRadius = new(12),
                    Width = 24, Height = 24, Child = SoftUi.Icon(expanded || approvalExpanded ? "fold" : "open", 13, "AccentOnWhite")
                });
                ((Border)arrow.Content).SetResourceReference(Border.BorderBrushProperty, "Edge");
                arrow.Width = arrow.Height = 24;
                arrow.HorizontalAlignment = HorizontalAlignment.Center;
                arrow.VerticalAlignment = VerticalAlignment.Center;
                arrow.Focusable = true;
                Grid.SetColumn(arrow, 1);
                NameTitleButton(arrow, name);
                arrow.Click += (_, _) => ChangePresentation(() =>
                {
                    var current = (Conversation)rowButton.DataContext;
                    if (State.Expanded == current.Key) ToggleRecords(current);
                    else if (HasApproval(current)) ToggleApproval(current);
                    else ToggleRecords(current);
                });
                layout.Children.Add(arrow);
                rowButton.Tag = arrow;
            }
            rowButton.PreviewKeyDown -= RowMenuKey;
            rowButton.PreviewKeyDown += RowMenuKey;
            if (waiting) wrapper.SetResourceReference(Border.BackgroundProperty, "Wait");
            else wrapper.Background = null;
            if (waiting && wrapper.Tag is not true && wrapper.IsLoaded) Motion.Fade(wrapper, 260);
            wrapper.Tag = waiting;
        }
        list.Children.Add(wrapper);
        if (approvalExpanded || expanded)
        {
            UIElement body;
            if (_approvalBody is { } approval && approvalExpanded)
            {
                if (approval.Parent is ScrollViewer previous) previous.Content = null;
                body = approval;
            }
            else body = Division(c, group!);
            _scroll = Scroller(body);
            Grid.SetRow(_scroll, 1);
            list.Children.Add(_scroll);
        }
    }

    private void RowMenuKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Right or Key.Apps) || sender is not Button { Tag: Button arrow }) return;
        e.Handled = true;
        arrow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void ToggleRecords(Conversation conversation)
    {
        CloseApproval();
        State.Toggle(conversation.Key);
        PresentationChanged?.Invoke();
        Render();
    }

    private static Border AskBadge(PendingAsk ask)
    {
        var open = ask.Kind == AskKind.Open;
        var text = SoftUi.Text(ask.QuestionCount > 1 ? ask.QuestionCount.ToString() : "!", 12,
            open ? "PrimaryText" : "AskRed", true);
        text.TextAlignment = TextAlignment.Center;
        return new Border { Width = 20, Height = 20, CornerRadius = new(10), Child = text,
            Background = open ? (Brush)Theme.Resources["AskRed"] : Brushes.White,
            BorderThickness = open ? new(0) : new(.7), BorderBrush = (Brush)Theme.Resources["Edge"] };
    }

    private static bool HasApproval(Conversation conversation) =>
        conversation.Ask?.Kind == AskKind.Approval && PanelPresentation.SupportsApproval(conversation.App);

    private void ChangePresentation(Action change)
    {
        if (RunPresentation is { } run) run(change);
        else change();
    }

    internal void CloseApproval()
    {
        _approvalCheck?.Cancel();
        _expandedApproval = null;
        _approvalBody = null;
    }

    private void ToggleApproval(Conversation conversation)
    {
        var same = _expandedApproval == conversation.Key;
        CloseApproval();
        if (!same)
        {
            if (State.Expanded is { } records) State.Toggle(records);
            _expandedApproval = conversation.Key;
            _approvalCollapsed = State.Collapsed;
            _approvalProjects = State.Projects;
            _approvalBody = ApprovalView.Create(false,
                () => { CloseApproval(); Render(); OpenConversation?.Invoke(conversation); }, action =>
                {
                    var target = _approvalTarget;
                    var current = Conversations.Concat(Recent).FirstOrDefault(c => c.Key == conversation.Key);
                    if (Busy || Target != target || current is null || !HasApproval(current)) return;
                    RunApproval?.Invoke(action, current, target);
                });
            CheckApproval(conversation);
        }
        PresentationChanged?.Invoke();
        Render();
    }

    private void CheckApproval(Conversation conversation)
    {
        _approvalCheck?.Cancel();
        var target = _approvalTarget = Target;
        _approvalBusy = Busy;
        var panel = _approvalBody!;
        var enable = (Action<bool>)panel.Tag;
        enable(false);
        if (Busy || !PanelPresentation.CanApprove(conversation, target) || ForegroundHandle?.Invoke() != target.Handle ||
            VerifyApproval is not { } verify) return;
        var cancellation = _approvalCheck = new();
        Safe.Fire(async () =>
        {
            try
            {
                if (await verify(conversation, target, cancellation.Token) && !cancellation.IsCancellationRequested &&
                    _approvalBody == panel && _approvalTarget == Target && !Busy && ForegroundHandle?.Invoke() == target.Handle)
                    enable(true);
            }
            finally
            {
                if (_approvalCheck == cancellation) _approvalCheck = null;
                cancellation.Dispose();
            }
        }, _ => { });
    }

    private UIElement Division(Conversation c, WorkGroup group)
    {
        var stack = new StackPanel { Margin = new(10, RecordsTop, 10, 9) };
        foreach (var step in group.PlanSteps)
        {
            var doing = step.Status == WorkStatus.Doing;
            var icon = step.Status == WorkStatus.Done ? "ok" : doing ? "run" : "wait";
            var text = SoftUi.Text(step.Text, 12.5, doing ? "Text" : "Secondary", doing);
            text.TextWrapping = TextWrapping.Wrap;
            text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            text.LineHeight = StepLineHeight;
            text.MaxHeight = 2 * StepLineHeight;
            text.ToolTip = new TextBlock { Text = text.Text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
            AutomationProperties.SetName(text, text.Text);
            var row = SoftUi.Columns([26, -1], SoftUi.Icon(icon, 14, doing ? "Accent" : "Secondary"), text);
            row.MinHeight = 2 * StepLineHeight;
            stack.Children.Add(row);
        }
        if (DivisionEnabled && !group.Assignments.IsEmpty)
        {
            stack.Children.Add(Person(group.Manager, group.ManagerWhat, group.Status, true));
            for (var i = 0; i < group.Assignments.Length; i++)
            { var assignment = group.Assignments[i]; stack.Children.Add(Person(assignment.Who, assignment.What, assignment.Status, false, i == group.Assignments.Length - 1)); }
        }
        var all = SoftUi.Button(Loc.Get("division.seeAll"), "more", () => Work?.Invoke(c.Key), 22);
        all.Background = null;
        all.ForegroundKey = "Text";
        var plan = group.PlanTotal > 0 ? PlanProgress(group) : new TextBlock();
        var footer = SoftUi.Columns([-1, 74], plan, all);
        footer.Margin = new(26, 4, 0, 0);
        stack.Children.Add(footer);
        return stack;
    }
    private static TextBlock PlanProgress(WorkGroup group) =>
        SoftUi.Text(Loc.Format("plan.progress", group.PlanDone, group.PlanTotal, group.PlanSteps.FirstOrDefault(p => p.Status == WorkStatus.Doing)?.Text ?? ""), 12, "Secondary");
    private static UIElement Person(WorkPerson person, string what, string status, bool manager, bool last = false)
    {
        var name = person.Observed ? person.DisplayName : Loc.Get("person.unconfirmed");
        var row = SoftUi.Columns([26, 96, -1, 16], SoftUi.TimelineDot(manager, last), SoftUi.Text(name, 12.5, "Text", true), SoftUi.Title(what, 12.5), SoftUi.Icon(status == WorkStatus.Done ? "ok" : status == WorkStatus.Unconfirmed ? "wait" : status == WorkStatus.Waiting ? "hand" : "run", 14)); row.Height = 27; return row;
    }
    private void AddProject(StackPanel list, ProjectEntry project, DateTimeOffset now)
    {
        var expanded = State.ExpandedProject == project.Key;
        var time = PanelPresentation.Relative(project.LastUsed, now);
        if (!_projectRows.TryGetValue(project.Key, out var cached))
        {
            var button = SoftUi.Row();
            button.Click += (_, _) =>
            {
                State.ToggleProject(((ProjectEntry)button.DataContext).Key);
                PresentationChanged?.Invoke();
                Render();
            };
            cached = new(button, "", "", false, "");
        }
        var row = cached.Button;
        row.DataContext = project;
        var name = AppName(project.App);
        if (row.Content is null || cached.Name != project.Name || cached.Time != time || cached.Expanded != expanded || cached.AppName != name)
        {
            var title = SoftUi.Title(project.Name, 13.5, "Text", expanded);
            title.Margin = new(8, 0, 4, 0);
            var app = SoftUi.Text(name, 11.5, "Secondary");
            var cells = SoftUi.Columns([18, -1, 73, Loc.IsChinese ? 66 : 88], SoftUi.Icon("dir", 15), title, app, SoftUi.RightText(time, 12, "Secondary"));
            cells.Height = 40;
            cells.Margin = new(10, 0, 10, 0);
            row.Content = cells;
            var state = time.Length == 0 ? Loc.Get("project.timeUnknown") : time;
            AutomationProperties.SetName(row, $"{title.Text} {name} {state}");
        }
        _projectRows[project.Key] = new(row, project.Name, time, expanded, name);
        if (!expanded)
        {
            list.Children.Add(row);
            return;
        }
        var content = new StackPanel { Margin = new(10, 0, 10, 9) };
        foreach (var c in PanelPresentation.ProjectConversations(project, Recent))
        {
            if (c.AppClosed || c.Ask is not null && !Conversations.Any(top => top.Key == c.Key && top.Ask is not null))
            {
                AddConversation(content, c);
                continue;
            }
            var symbol = SoftUi.Icon(c.Status switch { ConversationStatus.Waiting => "hand", ConversationStatus.Running => "run", ConversationStatus.Error => "err", ConversationStatus.Completed => "ok", _ => "back" }, 14, "Secondary");
            var title = SoftUi.Title(c.DisplayTitle, 12.5);
            var statusText = PanelPresentation.Relative(c.Activity, now);
            var status = SoftUi.RightText(statusText, 12, "Secondary");
            status.Margin = new(0, 0, 8, 0);
            var arrow = SoftUi.Icon("more", 13, "Secondary");
            var cells = SoftUi.Columns([14, 8, -1, Loc.IsChinese ? 76 : 96, 13], symbol, new Border(), title, status, arrow);
            var button = SoftUi.Row(cells);
            button.Height = 40;
            button.Click += (_, _) => OpenConversation?.Invoke(c);
            AutomationProperties.SetName(button, $"{title.Text} {AppName(c.App)} {ConversationRules.FullText(c.Status)}");
            content.Children.Add(button);
        }
        var open = SoftUi.Button(project.App == TargetApp.Nimbalyst ? Loc.Format("project.openIn", name) : Loc.Get("project.newChatHere"),
            "plus", () => OpenProject?.Invoke(project), 38, true);
        open.Margin = new(0, 7, 0, 2);
        content.Children.Add(open);
        list.Children.Add(Selected(SoftUi.Stack(row, content)));
    }
    private static readonly TargetApp[] NewChatApps = [TargetApp.Claude, TargetApp.Codex, TargetApp.Nimbalyst];

    private Grid Actions()
    {
        var roundButtons = new List<Button> { SoftUi.Round("find", Loc.Get("round.launcher"), () => Launcher?.Invoke(false)),
            SoftUi.Round("dir", Loc.Get("round.projects"), () => ChangePresentation(() => { State.ToggleProjects(); PresentationChanged?.Invoke(); Render(); }), State.Projects) };
        if (DivisionEnabled) roundButtons.Add(SoftUi.Round("tree", Loc.Get(ProgressMode ? "work.progress.title" : "round.work"), () => Work?.Invoke(null)));
        roundButtons.Add(SoftUi.Round(State.Collapsed ? "open" : "fold", State.Collapsed ? Loc.Get("round.expand") : Loc.Get("round.collapse"),
            () => ChangePresentation(() => { State.Collapsed = !State.Collapsed; PresentationChanged?.Invoke(); Render(); })));
        var newChat = SoftUi.Button(Loc.Get("button.newChat"), "plus", height: ActionHeight, compact: !Loc.IsChinese);
        AutomationProperties.SetName(newChat, Loc.Get("button.newChatChooseApp"));
        newChat.Click += (_, _) => ToggleNewChatMenu(newChat);
        _newChatButton = newChat;

        var grid = new Grid { Margin = new(0, ActionTop, 0, ActionBottom) };
        foreach (var button in roundButtons)
        {
            button.VerticalAlignment = VerticalAlignment.Center;
            button.Margin = new(0, 0, 8, 0);
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(button, grid.Children.Count);
            grid.Children.Add(button);
        }
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(newChat, grid.Children.Count);
        grid.Children.Add(newChat);
        return grid;
    }

    internal Border? NewChatMenuContent => _newChatMenu?.Content;
    internal bool HandleNewChatKey(Key key) => _newChatMenu?.HandleKey(key) == true;

    private void ToggleNewChatMenu(Button button)
    {
        if (_newChatMenu is not null) { CloseNewChatMenu(); return; }
        if (SuppressChatRequest()) return;
        var apps = NewChatApps.Select(Describe).OfType<AppDefinition>().ToArray();
        if (apps.Length == 1) { RequestNewChat(apps[0].Id); return; }
        if (apps.Length == 0) return;
        _menuForeground = ForegroundHandle?.Invoke();
        var menu = new NewChatMenu(button, apps, app =>
        {
            var sameForeground = ForegroundHandle?.Invoke() == _menuForeground;
            CloseNewChatMenu();
            if (sameForeground) RequestNewChat(app);
        }, CloseNewChatMenu);
        _newChatMenu = menu;
        menu.Show();
    }

    internal void CloseNewChatMenu()
    {
        var menu = _newChatMenu;
        _newChatMenu = null;
        _menuForeground = null;
        menu?.Close();
    }

    internal void NewChatForegroundChanged()
    {
        if (_newChatMenu is not null && ForegroundHandle?.Invoke() != _menuForeground) CloseNewChatMenu();
    }

    private bool SuppressChatRequest() => _openingChat || _lastChatRequest is long time &&
        Environment.TickCount64 - time < System.Windows.Forms.SystemInformation.DoubleClickTime;

    private void RequestNewChat(TargetApp app)
    {
        if (OpenNewChat is not { } open || SuppressChatRequest() || Describe(app) is null) return;
        _openingChat = true;
        _lastChatRequest = Environment.TickCount64;
        Safe.Fire(async () =>
        {
            try { await open(app); }
            finally { _openingChat = false; }
        });
    }
}
