using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AiKeypad;

internal sealed class LauncherInputState
{
    internal bool Composing { get; set; }
    internal int Selection { get; set; }
    internal bool Handle(Key key, int count)
    {
        if (Composing || key == Key.ImeProcessed) return false;
        if (key is Key.Up or Key.Down) { if (count > 0) Selection = Math.Clamp(Selection + (key == Key.Up ? -1 : 1), 0, count - 1); return true; }
        return key == Key.Enter;
    }
}
internal sealed class LauncherView : StackPanel
{
    internal TextBox Input { get; } = Box(23);
    internal TextBox NameBox { get; } = Box(14);
    internal TextBox FolderBox { get; } = Box(14);
    internal LauncherInputState State { get; } = new();
    private ImmutableArray<Recommendation> _recommended = [];
    // Stable identity of a row: the conversation or project id, never only its title. A repeated id is shown once.
    private static string RowKey(Recommendation r) => r.Kind + ":" + r.App + ":" + (r.Conversation?.Id ?? r.Project?.Id ?? r.SuggestedName ?? r.Title);
    internal ImmutableArray<Recommendation> Results { get => _recommended; set => _recommended = value.DistinctBy(RowKey).ToImmutableArray(); }
    internal int CachedRows => _rows.Count;
    internal QuotaSnapshot Quotas { get; set; } = new([], null);
    internal IReadOnlyList<AppDefinition> Apps { get; set; } = AppCatalog.BuiltIns;
    internal bool NewProject { get; set; }
    // "Just do it | Use roles": only while the division method is on and installed, text is typed and a new chat can start.
    internal bool RolesAvailable { get; set; }
    internal RoleChoice Roles { get; set; }
    internal bool RolesShown => RolesAvailable && !NewProject && !string.IsNullOrWhiteSpace(Input.Text) && Apps.Any(app => app.Has(AppCapability.Direct));
    private const int ListRows = 4;
    // The selector takes the top of the list area; the list then has one row less.
    // The text a chosen row sends: only a new chat with no project carries the roles line.
    internal string TextFor(Recommendation row, DivisionStartMode start) =>
        row.Kind == RecommendationKind.DirectConversation ? RoleChoices.Compose(Input.Text, RolesShown, Roles, start, row.App) : Input.Text;
    internal int VisibleCount => Math.Min(Results.Length, RolesShown ? ListRows - 1 : ListRows);
    private readonly Border _rolesHost = new() { Margin = new(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
    private bool _rolesWasShown;
    internal void ToggleRoles() { Roles = Roles == RoleChoice.JustDo ? RoleChoice.UseRoles : RoleChoice.JustDo; Render(); }
    internal Action<int>? Choose { get; set; }
    internal Action<TargetApp>? Direct { get; set; }
    private readonly StackPanel _results = new();
    private readonly StackPanel _fields = new();
    private readonly TextBlock _placeholder;
    private readonly StackPanel _ask = new();
    private readonly Dictionary<string, Border> _rows = [];
    internal LauncherView()
    {
        Width = 598;
        var inputGrid = new Grid(); inputGrid.Children.Add(Input); _placeholder = SoftUi.Text("", 23, "Secondary"); _placeholder.IsHitTestVisible = false; inputGrid.Children.Add(_placeholder);
        var inputSurface = new SoftSurface(inputGrid, "Glass", 22, new Thickness(24, 0, 24, 0)) { Height = 72 }; Children.Add(inputSurface);
        Input.TextChanged += (_, _) => { _placeholder.Visibility = Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; if (RolesShown != _rolesWasShown) Render(); };
        Children.Add(_rolesHost); Children.Add(_results);
        _fields.Margin = new(16, 4, 14, 2);
        foreach (var pair in new[] { (_nameLabel, NameBox), (_folderLabel, FolderBox) })
        {
            var row = SoftUi.Columns([76, -1], pair.Item1, new SoftSurface(pair.Item2, "Key", 13, new Thickness(14, 0, 14, 0)) { Height = 38 }); row.Margin = new(0, 8, 0, 0); _fields.Children.Add(row); _fieldRows.Add(row);
        }
        Children.Add(_fields); _ask.Margin = new(0, 11, 0, 0); Children.Add(_ask);
        ApplyLanguage();
    }
    private readonly TextBlock _nameLabel = SoftUi.Text("", 13, "InkSecondary"), _folderLabel = SoftUi.Text("", 13, "InkSecondary");
    private readonly List<Grid> _fieldRows = [];
    // Texts that are built once are set again when the language changes; the typed drafts are never touched.
    internal void ApplyLanguage()
    {
        _placeholder.Text = Loc.Get("launcher.placeholder"); _nameLabel.Text = Loc.Get("launcher.nameLabel"); _folderLabel.Text = Loc.Get("launcher.folderLabel");
        foreach (var row in _fieldRows) row.ColumnDefinitions[0].Width = new(Loc.IsChinese ? 76 : 104);
    }
    private static TextBox Box(double size)
    {
        var box = new TextBox { FontSize = size, BorderThickness = new(0), Background = null, VerticalContentAlignment = VerticalAlignment.Center, Padding = new(0), MaxLength = 4000 };
        box.SetResourceReference(Control.ForegroundProperty, "Ink"); box.SetResourceReference(Control.FontFamilyProperty, "UiFont"); box.SetResourceReference(TextBox.CaretBrushProperty, "Accent");
        return box;
    }
    internal void Render()
    {
        _results.Children.Clear(); foreach (var old in _rows.Keys.Except(Results.Select(RowKey)).ToArray()) _rows.Remove(old);
        State.Selection = Math.Clamp(State.Selection, 0, Math.Max(0, VisibleCount - 1));
        RenderRoles();
        for (var i = 0; i < VisibleCount; i++)
        {
            var index = i; var r = Results[i]; var selected = index == State.Selection;
            var key = RowKey(r);
            if (!_rows.TryGetValue(key, out var row)) { row = new Border { CornerRadius = new(19), Cursor = Cursors.Hand }; _rows[key] = row; }
            if (selected) row.SetResourceReference(Border.BackgroundProperty, "Selection"); else row.Background = null; row.BorderThickness = selected ? new(.8) : new(0); row.SetResourceReference(Border.BorderBrushProperty, "Inset");
            var icon = SoftUi.Round(r.Kind is RecommendationKind.Project or RecommendationKind.NewProject ? "dir" : r.Conversation?.Status == ConversationStatus.Waiting ? "hand" : "back", Loc.Get("launcher.open"), () => Choose?.Invoke(index));
            icon.Width = icon.Height = 40; icon.CornerRadius = new(20);
            var title = SoftUi.Title(r.Title, 15.5, "Ink", selected);
            AutomationProperties.SetName(icon, Loc.Format("launcher.openNamed", title.Text));
            var appName = Apps.FirstOrDefault(app => app.Id == r.App)?.DisplayName ?? r.App.ToString();
            var lines = SoftUi.Stack(title, SoftUi.Text(Loc.Format("launcher.reasonJoin", appName, JoinedReason(r.Reason)), 12.5, "InkSecondary"));
            var hint = SoftUi.Text(selected ? NewProject ? Loc.Get("launcher.hintCreate") : Loc.Get("launcher.hintOpen") : "", 12, "InkSecondary"); hint.HorizontalAlignment = HorizontalAlignment.Right;
            var grid = SoftUi.Columns([40, 13, -1, Loc.IsChinese ? 85 : 150], icon, new Border(), lines, hint);
            row.Child = grid; row.Padding = new(11, 9, 18, 9); row.Margin = new(0, 7, 0, 0);
            row.MouseLeftButtonUp -= RowClick; row.MouseLeftButtonUp += RowClick; row.Tag = index; _results.Children.Add(row);
        }
        _fields.Visibility = NewProject ? Visibility.Visible : Visibility.Collapsed;
        RenderQuotas();
    }
    private void RenderRoles()
    {
        _rolesWasShown = RolesShown; _rolesHost.Child = null; _rolesHost.Visibility = _rolesWasShown ? Visibility.Visible : Visibility.Collapsed;
        if (!_rolesWasShown) return;
        SoftButton Segment(string key, RoleChoice choice)
        {
            var b = SoftUi.Button(Loc.Get(key), height: 26, action: () => { Roles = choice; Render(); }); b.Padding = new(12, 0, 12, 0); b.FontSize = 12.5;
            if (Roles != choice) b.Background = null;
            AutomationProperties.SetHelpText(b, Roles == choice ? Loc.Get("guide.apps.checked") : ""); return b;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Segment("launcher.roles.direct", RoleChoice.JustDo)); row.Children.Add(Segment("launcher.roles.use", RoleChoice.UseRoles));
        var surface = new SoftSurface(row, "Slot", 13, new Thickness(3)) { ToolTip = Loc.Get("launcher.roles.tip") };
        AutomationProperties.SetName(surface, Loc.Get("launcher.roles.use") + ", " + Loc.Get("launcher.roles.tip"));
        _rolesHost.Child = surface;
    }
    // After "{app}, " an English reason continues the sentence, so it starts in lower case; on its own it keeps its capital.
    internal static string JoinedReason(string reason) => Loc.IsChinese || reason.Length == 0 ? reason : char.ToLowerInvariant(reason[0]) + reason[1..];
    internal void RenderQuotas()
    {
        _ask.Children.Clear(); var buttons = new List<UIElement>();
        foreach (var description in Apps.Where(app => app.Has(AppCapability.Direct)))
        {
            var app = description.Id;
            var account = Quotas.Accounts.FirstOrDefault(q => q.App == app);
            var quota = account?.FiveHourRemaining;
            var age = account?.Stale == true && account.AgeMinutes is { } minutes ? Loc.Format("quota.ageSuffix", minutes) : "";
            var remaining = account?.IsApi == true ? "" : quota is { } n
                ? (n < 10 ? Loc.Get("quota.low") : Loc.Format("quota.left", n.ToString("0"))) + age : Loc.Get("quota.leftUnknown");
            var label = SoftUi.Columns([-1, age.Length > 0 ? (Loc.IsChinese ? 112 : 150) : (Loc.IsChinese ? 70 : 132)], SoftUi.Text(Loc.Format("launcher.ask", description.DisplayName), 14, "Ink"),
                SoftUi.RightText(remaining, 12.5, account?.Stale == true ? "Secondary" : "InkSecondary"));
            var b = SoftUi.Button("", action: () => Direct?.Invoke(app), height: 50);
            b.HorizontalContentAlignment = HorizontalAlignment.Stretch; b.Padding = new(19.3, 0, 19.3, 0);
            b.Content = label; AutomationProperties.SetName(b, Loc.Format("launcher.ask", description.DisplayName)); buttons.Add(b);
        }
        _ask.Visibility = buttons.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (buttons.Count == 1) _ask.Children.Add(buttons[0]);
        if (buttons.Count == 2) _ask.Children.Add(SoftUi.Columns([-1, 9, -1], buttons[0], new Border(), buttons[1]));
    }
    private void RowClick(object sender, MouseButtonEventArgs e) { e.Handled = true; Choose?.Invoke((int)((Border)sender).Tag); }
}
// A window that never got the focus has nothing to lose: a Deactivated before any Activated (a locked screen, a
// foreground lock right after sign-in) must not hide it.
internal sealed class LauncherDismissal
{
    private bool _activated;
    internal void Shown() => _activated = false;
    internal void Activated() => _activated = true;
    internal bool HideOnDeactivated(bool busy)
    {
        var hide = _activated && !busy; _activated = false; return hide;
    }
}
internal sealed class LauncherWindow : Window
{
    private readonly LauncherDismissal _dismissal = new();
    private readonly ProjectCatalog _projects;
    private readonly ConversationService _conversations;
    private readonly QuotaService _quota;
    private readonly OpenActionService _open;
    private readonly MainWindow _panel;
    private readonly RecommendationService _recommend = new();
    private readonly LauncherView _view = new();
    private CancellationTokenSource? _request;
    private bool _busy, _closed;
    private string _plannedRoot = "";
    internal LauncherWindow(ProjectCatalog projects, ConversationService conversations, QuotaService quota,
        OpenActionService open, MainWindow panel, IReadOnlyList<AppDefinition>? apps = null)
    {
        _projects = projects; _conversations = conversations; _quota = quota; _open = open; _panel = panel;
        if (apps is not null) _view.Apps = apps;
        Theme.Attach(this); Title = Loc.Get("launcher.title"); Width = 620; SizeToContent = SizeToContent.Height; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true;
        var host = new Grid(); host.Children.Add(new SoftSurface(_view, "Shell", 32, new Thickness(11))); Content = host;
        _view.Choose = Choose; _view.Direct = Direct; _view.Input.TextChanged += (_, _) => { if (!_view.NewProject) Safe.Fire(() => Recommend()); };
        // Typing a new name plans the folder again (an existing name gets its -2 suffix); leaving the box shows the planned name.
        _view.NameBox.TextChanged += (_, _) => { if (_view.NewProject && _plannedRoot.Length > 0) _view.FolderBox.Text = PlanFor(_view.NameBox.Text).Folder; };
        _view.NameBox.LostKeyboardFocus += (_, _) => { if (_view.NewProject && _view.NameBox.Text.Length > 0 && NewProjectPlanner.FromFolder(_view.FolderBox.Text) is { } plan && plan.Name != _view.NameBox.Text) _view.NameBox.Text = plan.Name; };
        TextCompositionManager.AddPreviewTextInputStartHandler(this, (_, _) => _view.State.Composing = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(this, (_, _) => _view.State.Composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(this, (_, _) => _ = Dispatcher.BeginInvoke(() => _view.State.Composing = false, System.Windows.Threading.DispatcherPriority.Input));
        PreviewKeyDown += KeyDownHandler;
        Activated += (_, _) => _dismissal.Activated();
        Deactivated += (_, _) => { if (_dismissal.HideOnDeactivated(_busy)) Hide(); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) { _request?.Cancel(); _request = null; } };
        _quota.Changed += QuotaChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _quota.Changed -= QuotaChanged;
            _request?.Cancel();
        };
    }
    internal void RefreshRecommendations()
    {
        if (!_closed && IsVisible && !_view.NewProject) Safe.Fire(() => Recommend(), _panel.SetStatus);
    }
    private void QuotaChanged(QuotaSnapshot _) => Dispatcher.InvokeAsync(() =>
    {
        if (_closed || !IsVisible) return;
        var current = _quota.Current;
        if (ReferenceEquals(_view.Quotas, current)) return;
        _view.Quotas = current;
        _view.RenderQuotas();
    });
    internal void Present(bool newProject = false) => Safe.Fire(() => PresentAsync(newProject), _panel.SetStatus);
    internal void ApplicationsChanged()
    {
        _view.Apps = _panel.Apps.Visible;
        _view.Results = _view.Results.Where(r => _panel.Apps.Has(r.App, AppCapability.OpenLinks)).ToImmutableArray();
        if (_view.NewProject && !_panel.Apps.Has(TargetApp.Nimbalyst, AppCapability.NewProject)) _view.NewProject = false;
        if (!IsVisible) return;
        _view.Render();
        if (!_view.NewProject) Safe.Fire(() => Recommend(), _panel.SetStatus);
    }
    private async Task PresentAsync(bool newProject)
    {
        _view.NewProject = false; _view.State.Selection = 0; _view.Input.Text = ""; _view.Quotas = _quota.Current;
        _view.RolesAvailable = RoleChoices.Available(_panel.Settings, SkillDetector.Default.IsInstalled()); _view.Roles = RoleChoices.Default(_panel.Settings.DivisionStart);
        if (newProject) BeginNew(""); else _view.Render();
        _dismissal.Shown(); Show(); Measure(new Size(620, double.PositiveInfinity)); var work = _panel.WorkArea(); Left = work.Left + (work.Width - Width) / 2; Top = work.Top + Math.Max(0, (work.Height - DesiredSize.Height) / 3);
        Activate(); if (newProject) _view.NameBox.Focus(); else _view.Input.Focus(); Motion.Fade(this);
        if (!newProject) { await _projects.RefreshAsync(); await _conversations.ReadOnceAsync(); if (IsVisible) await Recommend(); }
    }
    // The language changed: every text of this window is set again. Drafts, the selected row and the new-project fields stay.
    internal void LanguageChanged()
    {
        Title = Loc.Get("launcher.title"); _view.ApplyLanguage();
        if (_view.NewProject && _panel.Apps.Find(TargetApp.Nimbalyst) is { } app)
        {
            var name = _view.NameBox.Text;
            _view.Results = [new(RecommendationKind.NewProject, app.Id, Loc.Format("rec.newProjectTitle", app.DisplayName, name), Loc.Get("launcher.newProjectReason"), 1, SuggestedName: name)];
        }
        _view.Render();
        if (!_closed && IsVisible && !_view.NewProject) Safe.Fire(() => Recommend(keepSelection: true), _panel.SetStatus);
    }
    private async Task Recommend(bool keepSelection = false)
    {
        _request?.Cancel(); var cancel = _request = new(); var input = _view.Input.Text;
        try
        {
            var apps = _panel.Apps.Visible;
            var projects = _projects.Current;
            var conversations = _conversations.Current;
            var result = await _recommend.UpdateAsync(new(input,
                projects with { Projects = projects.Projects.Where(p => apps.Any(a => a.Id == p.App && a.Has(AppCapability.Projects))).ToImmutableArray() },
                conversations with { Recent = conversations.Recent.Where(c => apps.Any(a => a.Id == c.App && a.Has(AppCapability.Conversations))).ToImmutableArray() },
                _quota.Current, DateTimeOffset.Now) { Apps = apps }, cancel.Token);
            if (!_closed && !cancel.IsCancellationRequested && !_view.NewProject) { _view.Results = result; if (!keepSelection) _view.State.Selection = 0; _view.Render(); }
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(_request, cancel)) _request = null; cancel.Dispose(); }
    }
    private void BeginNew(string name)
    {
        if (_panel.Apps.Find(TargetApp.Nimbalyst) is not { } app) return;
        _view.NewProject = true; _view.Results = [new(RecommendationKind.NewProject, app.Id, Loc.Format("rec.newProjectTitle", app.DisplayName, name), Loc.Get("launcher.newProjectReason"), 1, SuggestedName: name)]; _view.State.Selection = 0;
        var plan = PlanFor(name); _plannedRoot = plan.Root;
        _view.NameBox.Text = name.Length > 0 ? plan.Name : name; _view.FolderBox.Text = name.Length > 0 ? plan.Folder : plan.Root; _view.Render(); _view.NameBox.Focus();
    }
    private NewProjectPlan PlanFor(string name) => NewProjectPlanner.Plan(name, _panel.Settings.NewProjectRoot, _projects.Current.Projects);
    private void KeyDownHandler(object sender, KeyEventArgs e)
    {
        if (_view.State.Composing || e.Key == Key.ImeProcessed) return;
        if (e.Key == Key.Escape) { Hide(); e.Handled = true; return; }
        if (_view.NewProject && e.Key == Key.Enter) { e.Handled = true; Confirm(); return; }
        if (_view.NewProject) return;
        if (e.Key == Key.Tab && _view.RolesShown) { e.Handled = true; _view.ToggleRoles(); return; }
        if (!_view.State.Handle(e.Key, _view.VisibleCount)) return;
        e.Handled = true; if (e.Key == Key.Enter) Choose(_view.State.Selection); else _view.Render();
    }
    private void Choose(int index) => Safe.Fire(() => ChooseAsync(index), _panel.SetStatus);
    private async Task ChooseAsync(int index)
    {
        if (_busy || index < 0 || index >= _view.VisibleCount) return;
        var r = _view.Results[index]; _view.State.Selection = index;
        if (r.Kind == RecommendationKind.NewProject) { if (_view.NewProject) Confirm(); else BeginNew(r.SuggestedName ?? ""); return; }
        _busy = true;
        try
        {
            var result = r.Conversation is { } c ? await _open.OpenConversationAsync(c) : await _open.OpenProjectAsync(r.App, _view.TextFor(r, _panel.Settings.DivisionStart), r.Project);
            _panel.SetStatus(result.Status);
            if (result.Success)
            {
                if (r.Project is { } p && !_projects.Store.TryRecordChoice(_view.Input.Text, p)) _panel.ShowSaveNotice();
                Hide();
            }
        }
        finally { _busy = false; }
    }
    private void Confirm() => Safe.Fire(ConfirmAsync, _panel.SetStatus);
    private async Task ConfirmAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_view.NameBox.Text)) return;
        var plan = NewProjectPlanner.FromFolder(_view.FolderBox.Text); if (plan is null) { _panel.SetStatus(Loc.Get("launcher.invalidFolder")); return; }
        _busy = true;
        try { var result = await _open.CreateAndOpenProjectAsync(plan, _view.Input.Text, true, DateTimeOffset.Now); _panel.SetStatus(result.Status); if (result.Success) Hide(); }
        finally { _busy = false; }
    }
    private void Direct(TargetApp app) => Safe.Fire(() => DirectAsync(app), _panel.SetStatus);
    private async Task DirectAsync(TargetApp app)
    { if (_busy) return; _busy = true; try { var text = _view.TextFor(new(RecommendationKind.DirectConversation, app, "", "", 0), _panel.Settings.DivisionStart); var result = await _open.OpenProjectAsync(app, text); _panel.SetStatus(result.Status); if (result.Success) Hide(); } finally { _busy = false; } }
}
