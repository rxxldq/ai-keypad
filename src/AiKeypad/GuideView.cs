using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AiKeypad;

// Everything the tutorial, the prompt preview and the About page need from the running program; a fake stands in for it in tests.
internal interface IGuideHost
{
    PanelSettings Settings { get; }
    void SaveSettings(PanelSettings settings);
    Task<RolesInstallResult?> ApplyRolesAsync(DivisionStartMode? mode);
    void SetTheme(string theme);
    void SetLanguage(UiLanguage language);
    void OpenLicense();
    // The three apps the first page offers are written to the visibility setting here, and the lists follow at once.
    void ApplyAppChoice(IReadOnlyCollection<TargetApp> selected);
    IReadOnlyList<AppDefinition> InstalledApps { get; }
    bool DesktopIconOn { get; }
    bool? SetDesktopIcon(bool enabled);
    // The desktop and taskbar icons take effect when the user leaves the "keep it within reach" page.
    void ApplyPlace(bool? desktopIcon, bool? taskbarIcon);
    GuideFacts Facts();
    bool StartupEnabled { get; }
    string? StartupNotice => null;
    void SetStartup(bool enabled);
    void TurnOnUsage();
    void Recheck();
    Task<OpenResult> OpenInAsync(TargetApp app, string text);
    Task CopyAsync(string text);
    Task OpenLinkAsync(string link);
    void Status(string text);
    UpdateState Update { get; }
    void CheckForUpdate();
    void SetAutoUpdateCheck(bool enabled);
}

// One window shell (392 wide, two keys at the foot, secondary on the left and primary on the right) for the tutorial, the
// prompt preview and About. Choices and switches are saved at the moment they are made, except the apps (saved on "Continue")
// and the desktop and taskbar icons (applied on "Next"), so closing early changes nothing.
internal sealed class GuideView : StackPanel
{
    internal const double ShellWidth = 392, BodyHeight = 367, KeyHeight = 46;
    private readonly IGuideHost _host;
    private readonly GuideLinks _links;
    private readonly string _version, _windows;
    private GuidePage _promptFrom = GuidePage.Tips, _divisionBack = GuidePage.DivisionIntro;
    private DivisionStartMode? _roleMode;
    private RolesInstallResult? _rolesResult;
    private bool _installingRoles;
    private bool? _startupChoice;
    private GuidePrompt.Kind _promptKind = GuidePrompt.Kind.Setup;
    private int _skillHost;
    private string _notice = "";
    private Action? _primary;
    private GuideFacts? _renderedFacts;
    private bool _renderedStartup, _touched;
    private string? _renderedStartupNotice, _renderedInstalled;
    private ImmutableHashSet<TargetApp>? _selected;
    private bool? _desktop, _taskbar, _desktopActual;
    internal GuidePage Page { get; private set; } = GuidePage.Apps;
    internal string PromptText { get; private set; } = "";
    internal string Heading { get; private set; } = "";
    internal Action? Finished { get; set; }
    internal GuideView(IGuideHost host, GuideLinks? links = null, string? version = null, string? windows = null)
    {
        _host = host; _links = links ?? GuideLinks.Public;
        _version = version ?? VersionText(); _windows = windows ?? "Windows " + Environment.OSVersion.Version;
        Width = ShellWidth - 22;
        Render();
    }
    internal static string VersionText()
    {
        var v = typeof(GuideView).Assembly.GetName().Version ?? new Version(1, 0, 0);
        return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
    }

    // ---- navigation ----
    // Starting at the first page forgets what was drawn before: the choices are read again from the settings and from the system.
    internal void Show(GuidePage page)
    {
        if (page == GuidePage.Apps) { _selected = null; _touched = false; _desktop = _taskbar = _desktopActual = _startupChoice = null; }
        if (page == GuidePage.Settings) _desktopActual = _host.DesktopIconOn;
        Page = page; _notice = ""; Render();
    }
    private int Index => GuideFlow.Main.IndexOf(Page);
    internal void Next()
    {
        var index = Index;
        if (index >= 0 && index < GuideFlow.Main.Length - 1) Show(GuideFlow.Main[index + 1]); else Finish();
    }
    internal void Back()
    {
        if (Page == GuidePage.Prompt) { Show(_promptFrom); return; }
        if (Page == GuidePage.Division) { Show(GuidePage.DivisionIntro); return; }
        if (Page == GuidePage.DivisionIntro) { LeaveDivision(); return; }
        if (Index > 0) Show(GuideFlow.Main[Index - 1]);
    }
    internal void Finish() { MarkSeen(); Finished?.Invoke(); }
    internal void MarkSeen() { if (!_host.Settings.GuideSeen) _host.SaveSettings(_host.Settings with { GuideSeen = true }); }
    private void ShowPrompt(GuidePrompt.Kind kind) { _promptFrom = Page; _promptKind = kind; Show(GuidePage.Prompt); }
    internal void OpenDivision(GuidePage from = GuidePage.DivisionIntro)
    {
        _divisionBack = from;
        _rolesResult = null;
        _roleMode = _host.Settings.Division ? _host.Settings.DivisionStart : null;
        Show(_host.Settings.Division ? GuidePage.Division : GuidePage.DivisionIntro);
    }

    private void LeaveDivision()
    {
        if (_divisionBack is GuidePage.Tips or GuidePage.Settings) { Show(_divisionBack); return; }
        _host.SaveSettings(_host.Settings with { SkillHintDismissed = true });
        Finish();
    }
    private ImmutableHashSet<TargetApp> Selected => _selected ??= AppChoice.Initial(_host.Settings, _host.InstalledApps);
    // What the apps the user keeps ask of the division method, read from what is saved.
    private GuideUse CurrentUse() => AppChoice.Use(AppChoice.Initial(_host.Settings, _host.InstalledApps));
    private void Toggle(TargetApp id) { _touched = true; _selected = Selected.Contains(id) ? Selected.Remove(id) : Selected.Add(id); Render(preserveInteraction: true); }
    private void ContinueApps() { _host.ApplyAppChoice([.. Selected]); Next(); }
    private void LeavePlace()
    {
        // The desktop is touched only when its switch differs from what was found when this page was first drawn; the taskbar setting is only a flag.
        var desktop = _desktop ?? DesktopDefault;
        _host.ApplyPlace(desktop == DesktopActual ? null : desktop, _taskbar ?? TaskbarDefault);
        if (_startupChoice is { } startup && startup != _host.StartupEnabled) _host.SetStartup(startup);
        Next();
    }
    // First run: both are offered on. Afterwards the switches show what is really there.
    // What is on the desktop, looked at once per visit to this page: the folder is not read again on every redraw.
    private bool DesktopActual => _desktopActual ??= _host.DesktopIconOn;
    private bool DesktopDefault => !_host.Settings.GuideSeen || DesktopActual;
    private bool TaskbarDefault => !_host.Settings.GuideSeen || _host.Settings.TaskbarIcon;
    private string InstalledKey() => string.Join(",", _host.InstalledApps.Select(a => a.Id.Id).Order());
    private void ChooseStart(DivisionStartMode? mode)
    {
        _roleMode = mode;
        _rolesResult = null;
        Render(preserveInteraction: true);
    }

    private void InstallRoles() => Safe.Fire(InstallRolesAsync, _ => { });

    private async Task InstallRolesAsync()
    {
        if (_installingRoles) return;
        if (_rolesResult is { Errors.Count: 0 } ready && (_roleMode is null || ready.Succeeded))
        { LeaveDivision(); return; }
        _installingRoles = true;
        try
        {
            Render(preserveInteraction: true);
            _rolesResult = await _host.ApplyRolesAsync(_roleMode);
        }
        finally
        {
            _installingRoles = false;
            if (Page == GuidePage.Division) Render(preserveInteraction: true);
        }
    }
    internal bool HandleKey(Key key, ButtonBase? focused = null)
    {
        var action = GuideKeys.Map(key, Page);
        switch (action)
        {
            case GuideKeyAction.Close: Finish(); break;
            case GuideKeyAction.Primary:
                if (focused is null) _primary?.Invoke();
                else if (focused.IsEnabled) focused.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                break;
            case GuideKeyAction.Toggle:
                if (focused is null || !focused.IsEnabled) return false;
                focused.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); break;
            case GuideKeyAction.Back: Back(); break;
            default: return false;
        }
        return true;
    }
    // The pages that follow what is detected stay current while they are open; the others are left alone so nothing under the pointer moves.
    internal void Refresh()
    {
        if (Page == GuidePage.Apps)
        {
            if (InstalledKey() != _renderedInstalled)
            {
                if (!_touched) _selected = null;
                Render(preserveInteraction: true);
            }
            return;
        }
        if (Page is not (GuidePage.Place or GuidePage.Prompt)) return;
        var facts = _host.Facts();
        var sameFacts = _renderedFacts is not null && _renderedFacts.Apps.SequenceEqual(facts.Apps);
        if (sameFacts && (Page == GuidePage.Prompt || (_renderedStartup == _host.StartupEnabled &&
            _renderedStartupNotice == _host.StartupNotice))) return;
        Render(facts, preserveInteraction: true);
    }

    private static IEnumerable<ButtonBase> Buttons(DependencyObject root)
    {
        if (root is ButtonBase button) yield return button;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in Buttons(child)) yield return descendant;
    }

    // ---- building blocks ----
    private static TextBlock Wrapped(string text, double size, string color, bool bold = false)
    {
        var t = SoftUi.Text(text, size, color, bold); t.TextWrapping = TextWrapping.Wrap; t.TextTrimming = TextTrimming.None; t.VerticalAlignment = VerticalAlignment.Top; return t;
    }
    private static Button Quiet(string text, Action action, string color = "Accent", bool arrow = false, bool underline = false)
    {
        var b = SoftUi.Row(); var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var label = SoftUi.Text(text, 13, color);
        if (underline) label.TextDecorations = TextDecorations.Underline;
        line.Children.Add(label);
        if (arrow) { var icon = SoftUi.Icon("more", 13, color); icon.Margin = new(3, 0, 0, 0); line.Children.Add(icon); }
        b.Content = line; b.Click += (_, _) => action(); AutomationProperties.SetName(b, UiText.Safe(text)); return b;
    }
    private static UIElement Divider() => SoftUi.Line(0, 0);
    // A row of the status page: symbol, two lines of text, something on the right.
    private static Grid Row(string icon, string iconColor, string title, string desc, UIElement? right)
    {
        var symbol = SoftUi.Icon(icon, 16, iconColor); symbol.VerticalAlignment = VerticalAlignment.Center;
        var lines = SoftUi.Stack(SoftUi.Text(title, 14, "Text"));
        lines.VerticalAlignment = VerticalAlignment.Center; lines.Margin = new(0, 6, 8, 6);
        var grid = SoftUi.Columns([20, 12, -1, 0], symbol, new Border(), lines, right ?? new Border());
        grid.ColumnDefinitions[3].Width = GridLength.Auto; grid.MinHeight = 50;
        AutomationProperties.SetName(grid, UiText.Safe(title));
        if (right is not null && desc.Length > 0) AutomationProperties.SetHelpText(right, UiText.Safe(desc));
        return grid;
    }
    private static UIElement Switch(bool on, Action toggle, string name)
    {
        var knob = new Border { Width = 19, Height = 19, CornerRadius = new(10), Background = Brushes.White, BorderThickness = new(.7), VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new(3, 0, 3, 0) };
        knob.SetResourceReference(Border.BorderBrushProperty, "Edge");
        var track = new Border { Width = 42, Height = 25, CornerRadius = new(13), Child = knob, BorderThickness = new(.7) };
        track.SetResourceReference(Border.BackgroundProperty, on ? "Primary" : "Line"); track.SetResourceReference(Border.BorderBrushProperty, "Edge");
        var b = SoftUi.Row(track); b.Click += (_, _) => toggle(); AutomationProperties.SetName(b, UiText.Safe(name));
        AutomationProperties.SetHelpText(b, on ? Loc.Get("guide.state.ready") : ""); return b;
    }
    private static SoftButton Small(string text, Action action)
    {
        var b = SoftUi.Button(text, action: action, height: 32); b.Padding = new(14, 0, 14, 0); return b;
    }
    private static UIElement Footer(string? secondary, Action? secondaryAction, string primary, Action primaryAction, double? ratio = null)
    {
        var grid = new Grid { Margin = new(0, 11, 0, 1) };
        if (secondary is null) { grid.Children.Add(SoftUi.Button(primary, action: primaryAction, height: KeyHeight, primary: true)); return grid; }
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new(9) }); grid.ColumnDefinitions.Add(new() { Width = new(ratio ?? 1.25, GridUnitType.Star) });
        var left = SoftUi.Button(secondary, action: secondaryAction, height: KeyHeight); var right = SoftUi.Button(primary, action: primaryAction, height: KeyHeight, primary: true);
        Grid.SetColumn(right, 2); grid.Children.Add(left); grid.Children.Add(right); return grid;
    }
    private static UIElement Footer(IReadOnlyList<(string Text, Action Run)> others, string primary, Action primaryAction)
    {
        var grid = new Grid { Margin = new(0, 11, 0, 1) }; var column = 0;
        foreach (var (text, run) in others)
        {
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new(9) });
            var b = SoftUi.Button(text, action: run, height: KeyHeight); Grid.SetColumn(b, column); grid.Children.Add(b); column += 2;
        }
        grid.ColumnDefinitions.Add(new() { Width = new(others.Count == 0 ? 1 : 1.25, GridUnitType.Star) });
        var main = SoftUi.Button(primary, action: primaryAction, height: KeyHeight, primary: true); Grid.SetColumn(main, column); grid.Children.Add(main); return grid;
    }

    // ---- pages ----
    private ScrollViewer? _scroll;
    internal void Render(GuideFacts? facts = null, bool preserveInteraction = false)
    {
        var focused = preserveInteraction ? Keyboard.FocusedElement as ButtonBase : null;
        var focusName = focused is null ? null : AutomationProperties.GetName(focused);
        var peers = focusName is null ? [] : Buttons(this).Where(b => AutomationProperties.GetName(b) == focusName).ToArray();
        var focusIndex = focused is null ? -1 : Array.IndexOf(peers, focused);
        var offset = preserveInteraction ? _scroll?.VerticalOffset : null;
        _scroll = null;
        _renderedFacts = Page is GuidePage.Place or GuidePage.Prompt ? facts ?? _host.Facts() : null;
        Children.Clear(); _primary = null; var title = ""; var sub = ""; UIElement body; UIElement footer;
        switch (Page)
        {
            case GuidePage.Apps: (title, sub, body, footer) = Apps(); break;
            case GuidePage.Place: (title, sub, body, footer) = Place(_renderedFacts!); break;
            case GuidePage.HowTo: (title, sub, body, footer) = HowTo(); break;
            case GuidePage.Tips: (title, sub, body, footer) = Tips(); break;
            case GuidePage.DivisionIntro: (title, sub, body, footer) = DivisionIntro(); break;
            case GuidePage.Division: (title, sub, body, footer) = Division(); break;
            case GuidePage.Settings: (title, sub, body, footer) = SettingsPage(); break;
            case GuidePage.Prompt: (title, sub, body, footer) = Prompt(_renderedFacts!); break;
            default: (title, sub, body, footer) = About(); break;
        }
        Heading = title;
        var content = new Grid();
        content.RowDefinitions.Add(new() { Height = GridLength.Auto }); content.RowDefinitions.Add(new() { Height = GridLength.Auto }); content.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        var heading = SoftUi.Text(title, 20, "Text", true);
        var top = SoftUi.Columns([-1, 0], heading, Index >= 0 ? SoftUi.RightText(Loc.Format("guide.page", Index + 1, GuideFlow.Main.Length), 12, "Secondary") : new Border());
        top.ColumnDefinitions[1].Width = GridLength.Auto;
        var subtitle = Wrapped(_notice.Length > 0 ? _notice : sub, 13, "Secondary"); subtitle.Margin = new(0, 5, 0, 12);
        if (sub.Length == 0 && _notice.Length == 0) subtitle.Visibility = Visibility.Collapsed;
        Grid.SetRow(subtitle, 1); Grid.SetRow(body, 2); content.Children.Add(top); content.Children.Add(subtitle); content.Children.Add(body);
        AutomationProperties.SetName(content, UiText.Safe(title));
        var surface = new SoftSurface(content, "Glass", 22, new Thickness(20, 20, 20, 14));
        if (Page == GuidePage.Apps) surface.MinHeight = BodyHeight;
        else if (Index >= 0 || Page == GuidePage.Prompt) surface.Height = BodyHeight;
        Children.Add(surface);
        Children.Add(footer);
        foreach (var button in Buttons(this)) button.Focusable = true;
        if (focusIndex >= 0)
            Buttons(this).Where(b => AutomationProperties.GetName(b) == focusName).ElementAtOrDefault(focusIndex)?.Focus();
        if (offset is { } previous) _scroll?.ScrollToVerticalOffset(previous);
    }

    // Page 1: which AI apps the keypad shows.
    private (string, string, UIElement, UIElement) Apps()
    {
        _renderedInstalled = InstalledKey();
        var installed = _host.InstalledApps; var selected = Selected;
        var body = new StackPanel();
        foreach (var id in AppChoice.Choices)
            body.Children.Add(AppCard(id, selected.Contains(id), installed.Any(a => a.Id == id)));
        var found = AppChoice.Choices.Any(id => installed.Any(a => a.Id == id));
        var optionalNote = !installed.Any(a => a.Id == TargetApp.Nimbalyst) &&
            installed.Any(a => a.Id == TargetApp.Claude || a.Id == TargetApp.Codex);
        var note = Wrapped(optionalNote ? Loc.Get("guide.apps.nimbalyst.optionalNote") : found ? selected.Count switch
        {
            0 => Loc.Get("guide.apps.none"),
            1 => Loc.Format("guide.apps.one", AppCatalog.BuiltIn(selected.First())?.DisplayName ?? ""),
            _ => Loc.Get("guide.apps.many")
        } : Loc.Get("guide.apps.install"), 12, "Secondary");
        var recheck = !found || optionalNote;
        var line = AutoLast(SoftUi.Columns([-1, 0], note, recheck ? Small(Loc.Get("guide.btn.recheck"), _host.Recheck) : new Border()));
        line.Margin = new(2, 12, 0, recheck ? 4 : 0); line.MinHeight = 34; note.VerticalAlignment = VerticalAlignment.Center;
        if (recheck) note.Margin = new(0, 0, 8, 0);
        body.Children.Add(line);
        Action next = ContinueApps; var footer = Footer(null, null, Loc.Get("guide.btn.continue"), next);
        if (selected.Count == 0) footer.IsEnabled = false; else _primary = next;
        return (Loc.Get("guide.title.apps"), Loc.Get("guide.sub.apps"), body, footer);
    }
    private UIElement AppCard(TargetApp id, bool on, bool found)
    {
        var optional = id == TargetApp.Nimbalyst && !found;
        var name = AppCatalog.BuiltIn(id)?.DisplayName ?? id.Id;
        var desc = Loc.Get(optional ? "guide.apps.nimbalyst.optionalDesc" : "guide.apps." + id.Id + ".desc");
        var box = new Border { Width = 20, Height = 20, CornerRadius = new(6), BorderThickness = new(1.6), VerticalAlignment = VerticalAlignment.Center };
        if (on) { box.SetResourceReference(Border.BackgroundProperty, "Primary"); box.SetResourceReference(Border.BorderBrushProperty, "Primary"); var tick = SoftUi.Icon("ok", 14, "PrimaryText"); tick.HorizontalAlignment = HorizontalAlignment.Center; box.Child = tick; }
        else box.SetResourceReference(Border.BorderBrushProperty, "Inset");
        var text = SoftUi.Stack(SoftUi.Text(name, 15, "Ink", true), Wrapped(desc, 12.5, "InkSecondary")); text.VerticalAlignment = VerticalAlignment.Center;
        var card = new Border { CornerRadius = new(16), BorderThickness = new(on ? 2 : .8), Padding = new(on ? 13 : 14.2, on ? 9 : 10.2, on ? 14 : 15.2, on ? 9 : 10.2), Margin = new(0, id == TargetApp.Claude ? 0 : 10, 0, 0), Cursor = Cursors.Hand };
        card.SetResourceReference(Border.BackgroundProperty, "Key"); card.SetResourceReference(Border.BorderBrushProperty, on ? "GuideSelectedOutline" : "Edge");
        var button = SoftUi.Row(); button.Click += (_, _) => Toggle(id);
        AutomationProperties.SetName(button, UiText.Safe(name + ", " + desc));
        AutomationProperties.SetHelpText(button, Loc.Get(on ? "guide.apps.checked" : "guide.apps.unchecked"));
        AutomationProperties.SetItemStatus(button, Loc.Get(on ? "guide.apps.checked" : "guide.apps.unchecked"));
        if (optional)
        {
            button.Content = SoftUi.Columns([22, 11, -1], box, new Border(), text);
            var link = Quiet(Loc.Get("guide.apps.nimbalyst.get"), () => OpenLink(PublicLinks.Nimbalyst), "AccentOnWhite", underline: true);
            link.Margin = new(8, 0, 0, 0);
            card.Child = AutoLast(SoftUi.Columns([-1, 0], button, link));
            return card;
        }
        var right = SoftUi.RightText(Loc.Get(found ? "guide.apps.found" : "guide.apps.missing"), 12.5, "InkSecondary"); right.Margin = new(8, 0, 0, 0);
        card.Child = AutoLast(SoftUi.Columns([22, 11, -1, 0], box, new Border(), text, right));
        button.Content = card;
        return button;
    }

    // Page 2: the desktop icon, the taskbar icon and opening at sign-in (and the Claude usage line when it is needed).
    private (string, string, UIElement, UIElement) Place(GuideFacts facts)
    {
        var rows = new StackPanel();
        void Add(UIElement row) { if (rows.Children.Count > 0) rows.Children.Add(Divider()); rows.Children.Add(row); }
        var desktop = _desktop ?? DesktopDefault; var taskbar = _taskbar ?? TaskbarDefault;
        Add(Row("dir", desktop ? "Accent" : "Secondary", Loc.Get("guide.place.desktop"), Loc.Get("guide.place.desktop.desc"),
            Switch(desktop, () => { _desktop = !desktop; Render(preserveInteraction: true); }, Loc.Get("guide.place.desktop"))));
        Add(Row("minimize", taskbar ? "Accent" : "Secondary", Loc.Get("guide.place.taskbar"), Loc.Get("guide.place.taskbar.desc"),
            Switch(taskbar, () => { _taskbar = !taskbar; Render(preserveInteraction: true); }, Loc.Get("guide.place.taskbar"))));
        var startupOn = _renderedStartup = _host.StartupEnabled;
        var notice = _renderedStartupNotice = _host.StartupNotice;
        var startup = _startupChoice ?? startupOn;
        Add(Row("back", startup ? "Accent" : "Secondary", Loc.Get("guide.place.startup"), Loc.Get("guide.place.startup.desc"),
            Switch(startup, () => { _startupChoice = !startup; Render(preserveInteraction: true); }, Loc.Get("guide.place.startup"))));
        if (notice is not null) rows.Children.Add(Wrapped(notice, 12, "Secondary"));
        var claude = facts.Apps.FirstOrDefault(a => a.App.Id == TargetApp.Claude && a.Usage == UsageState.Off);
        if (claude is not null && Selected.Contains(TargetApp.Claude))
            Add(Row("idle", "Secondary", Loc.Format("guide.usage.title", claude.App.DisplayName), Loc.Get("guide.place.usage.desc"),
                Small(Loc.Get("guide.btn.turnOn"), () => { _host.TurnOnUsage(); Render(preserveInteraction: true); })));
        // Only one line of trouble is mentioned here: a chosen app that needs a first sign-in.
        var login = facts.Apps.FirstOrDefault(a => a.State == AppReadiness.NeedsLogin && Selected.Contains(a.App.Id));
        var sub = login is null ? Loc.Get("guide.sub.place") : Loc.Format("guide.sub.login", login.App.DisplayName);
        Action next = LeavePlace; _primary = next;
        return (Loc.Get("guide.title.place"), sub, rows, Footer(Loc.Get("guide.btn.back"), Back, Loc.Get("guide.btn.next"), next));
    }

    private static Grid Item(UIElement symbol, string title, string desc)
    {
        var lines = SoftUi.Stack(SoftUi.Text(title, 14, "Text"));
        lines.Children.Add(Wrapped(desc, 12, "Secondary")); lines.VerticalAlignment = VerticalAlignment.Center; lines.Margin = new(0, 5, 0, 5);
        var row = SoftUi.Columns([46, 13, -1], symbol, new Border(), lines); row.MinHeight = 50; AutomationProperties.SetName(row, UiText.Safe(title + " " + desc)); return row;
    }

    // Page 3: the four things worth knowing.
    private (string, string, UIElement, UIElement) HowTo()
    {
        var rows = new StackPanel();
        UIElement Pill()
        {
            var inner = SoftUi.Icon("hand", 14, "WaitText"); inner.HorizontalAlignment = HorizontalAlignment.Center;
            return new SoftSurface(inner, "Wait", 9) { Width = 44, Height = 24, BorderThickness = new(0), HorizontalAlignment = HorizontalAlignment.Center };
        }
        UIElement Key(string icon) { var r = SoftUi.Round(icon, ""); r.ToolTip = null; r.IsHitTestVisible = false; r.HorizontalAlignment = HorizontalAlignment.Center; AutomationProperties.SetName(r, ""); return r; }
        rows.Children.Add(Item(Pill(), Loc.Get("guide.how.waiting"), Loc.Get("guide.how.waiting.desc")));
        rows.Children.Add(Item(Key("run"), Loc.Get("guide.how.click"), Loc.Get("guide.how.click.desc")));
        rows.Children.Add(Item(Key("find"), Loc.Get("guide.how.today"), Loc.Get("guide.how.today.desc")));
        rows.Children.Add(Item(Key("plus"), Loc.Get("guide.how.newChat"), Loc.Get("guide.how.newChat.desc")));
        _primary = Next;
        return (Loc.Get("guide.title.how"), Loc.Get("guide.sub.how"), rows, Footer(Loc.Get("guide.btn.back"), Back, Loc.Get("guide.btn.next"), Next));
    }

    // Page 4: what to do when something looks off, and the quiet way into the division page.
    private (string, string, UIElement, UIElement) Tips()
    {
        var rows = new StackPanel();
        UIElement Mark(string icon) { var i = SoftUi.Icon(icon, 18, "Accent"); i.HorizontalAlignment = HorizontalAlignment.Center; return i; }
        rows.Children.Add(Item(Mark("find"), Loc.Get("guide.tip.nochats"), Loc.Get("guide.tip.nochats.desc")));
        rows.Children.Add(Item(Mark("minimize"), Loc.Get("guide.tip.inway"), Loc.Get("guide.tip.inway.desc")));
        rows.Children.Add(Item(Mark("more"), Loc.Get("guide.tip.menu"), Loc.Get("guide.tip.menu.desc")));
        rows.Children.Add(Item(Mark("hand"), Loc.Get("guide.tip.unsure"), Loc.Get("guide.tip.unsure.desc")));
        var roles = Quiet(Loc.Get("guide.btn.roles"), () => OpenDivision(Page), arrow: true); roles.HorizontalAlignment = HorizontalAlignment.Left; roles.Margin = new(0, 6, 0, 0); rows.Children.Add(roles);
        _primary = Finish;
        return (Loc.Get("guide.title.tips"), Loc.Get("guide.sub.tips"), rows, Footer(Loc.Get("guide.btn.back"), Back, Loc.Get("guide.btn.start"), Finish));
    }

    private (string, string, UIElement, UIElement) DivisionIntro()
    {
        var body = SoftUi.Stack(RolesCompany.Create());
        for (var i = 1; i <= 3; i++)
        {
            var text = SoftUi.Text(Loc.Get("roles.benefit." + i), 13.5, "Text");
            var row = SoftUi.Columns([22, -1], SoftUi.Icon("ok", 13, "Accent"), text);
            row.Height = 27;
            body.Children.Add(row);
        }
        Action choose = () => Show(GuidePage.Division);
        _primary = choose;
        return (Loc.Get("roles.intro"), Loc.Get("roles.example"), body,
            Footer(Loc.Get("guide.btn.notNow"), LeaveDivision, Loc.Get("roles.choose"), choose));
    }

    private (string, string, UIElement, UIElement) Division()
    {
        var cards = new StackPanel();
        foreach (var mode in new DivisionStartMode?[] { null, DivisionStartMode.Ask, DivisionStartMode.Auto, DivisionStartMode.Manual })
        {
            var label = Loc.Get("roles.mode." + (mode is { } start ? DivisionStarts.Name(start) : "off"));
            var mark = SoftUi.Icon(mode == _roleMode ? "ok" : "radio", 16, "AccentOnWhite");
            var button = SoftUi.Button(label, action: () => ChooseStart(mode), height: 46);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Content = SoftUi.Columns([30, -1], mark, SoftUi.Text(label, 14, "Ink"));
            button.Margin = new(0, 0, 0, 8);
            if (mode == _roleMode) button.SetResourceReference(Control.BackgroundProperty, "Slot");
            AutomationProperties.SetHelpText(button, mode == _roleMode ? Loc.Get("guide.apps.checked") : "");
            cards.Children.Add(button);
        }
        var result = _rolesResult;
        var completed = result is not null && result.Errors.Count == 0 && (_roleMode is null || result.Succeeded);
        if (result?.NeedsNode == true)
            cards.Children.Add(AutoLast(SoftUi.Columns([-1, 0], Wrapped(Loc.Get("roles.node"), 12, "Secondary"),
                Quiet(Loc.Get("roles.nodeLink"), () => OpenLink(PublicLinks.Node)))));
        if (result is not null && !completed)
        {
            var help = Quiet(Loc.Get("guide.btn.aiInstall"), () => ShowPrompt(GuidePrompt.Kind.Skill));
            help.HorizontalAlignment = HorizontalAlignment.Left;
            cards.Children.Add(help);
        }
        _primary = InstallRoles;
        var sub = _installingRoles ? Loc.Get("roles.installing") : result is null ? Loc.Get("roles.everyday")
            : completed && _roleMode is null ? Loc.Get("roles.off")
            : completed ? result.Message : Loc.Format("roles.failed", result.Message);
        var footer = Footer(Loc.Get("guide.btn.back"), Back, Loc.Get(completed ? "roles.finish" : "roles.done"), InstallRoles);
        cards.IsEnabled = footer.IsEnabled = !_installingRoles;
        return (Loc.Get("guide.div.when"), sub, cards, footer);
    }

    private static Grid AutoLast(Grid grid)
    {
        grid.ColumnDefinitions[^1].Width = GridLength.Auto;
        return grid;
    }

    private (string, string, UIElement, UIElement) SettingsPage()
    {
        var body = new StackPanel { Margin = new(0, 12, 0, 0) };
        var settings = _host.Settings;
        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var theme in Theme.Palettes)
        {
            var color = (Color)ColorConverter.ConvertFromString(theme.Id == "graphite" ? theme.GlassTop : theme.AccentTop);
            var fill = new Border { Background = new SolidColorBrush(color), Width = 22, Height = 22, CornerRadius = new(11) };
            var ring = new Border { Width = 29, Height = 29, CornerRadius = new(15), BorderThickness = new(1.3), Child = fill };
            var selected = theme.Id == settings.Theme;
            if (selected) ring.SetResourceReference(Border.BorderBrushProperty, "Accent");
            var button = SoftUi.Row(ring);
            button.Margin = new(0, 0, 11, 0);
            button.Click += (_, _) => { _host.SetTheme(theme.Id); Render(preserveInteraction: true); };
            var name = Loc.Get("theme." + theme.Id);
            button.ToolTip = name;
            AutomationProperties.SetName(button, name);
            AutomationProperties.SetHelpText(button, selected ? Loc.Get("guide.apps.checked") : "");
            swatches.Children.Add(button);
        }
        void AddSection(string key, UIElement content)
        {
            var label = SoftUi.Text(Loc.Get(key), 13, "Text");
            label.Margin = new(0, 0, 0, 5);
            body.Children.Add(label);
            body.Children.Add(content);
            ((FrameworkElement)content).Margin = new(0, 0, 0, 9);
        }
        Button Option(string name, bool on, Action choose, bool enabled = true)
        {
            var button = SoftUi.Button(name, action: choose, height: 33);
            button.IsEnabled = enabled;
            button.Margin = new(0, 0, 4, 0);
            if (on) button.SetResourceReference(Control.BackgroundProperty, "Slot");
            AutomationProperties.SetHelpText(button, on ? Loc.Get("guide.apps.checked") : "");
            return button;
        }
        Button Language(string key, UiLanguage lang) => Option(Loc.Get(key), Loc.ParseStored(settings.Language) == lang, () =>
        {
            _host.SetLanguage(lang); Render(preserveInteraction: true);
        });
        AddSection("tray.colors", swatches);
        AddSection("settings.language", SoftUi.Columns([-1, -1, -1], Language("tray.lang.system", UiLanguage.System),
            Language("tray.lang.zh", UiLanguage.Chinese), Language("tray.lang.en", UiLanguage.English)));
        var selectedApps = AppChoice.Initial(settings, _host.InstalledApps);
        var apps = AppChoice.Choices.Select(id => (UIElement)Option(AppCatalog.BuiltIn(id)!.DisplayName, selectedApps.Contains(id), () =>
        {
            var next = selectedApps.Contains(id) ? selectedApps.Remove(id) : selectedApps.Add(id);
            if (next.Count == 0) return;
            _host.ApplyAppChoice([.. next]); Render(preserveInteraction: true);
        }, !selectedApps.Contains(id) || selectedApps.Count > 1)).ToArray();
        AddSection("tray.apps", SoftUi.Columns([-1, -1, -1], apps));

        var desktop = DesktopActual;
        var startup = _host.StartupEnabled;
        body.Children.Add(SettingSwitch("guide.place.desktop", desktop, () =>
        {
            _desktopActual = _host.SetDesktopIcon(!desktop) ?? desktop; Render(preserveInteraction: true);
        }));
        body.Children.Add(SettingSwitch("guide.place.taskbar", settings.TaskbarIcon, () =>
        {
            _host.ApplyPlace(null, !settings.TaskbarIcon); Render(preserveInteraction: true);
        }));
        body.Children.Add(SettingSwitch("guide.place.startup", startup, () =>
        {
            _host.SetStartup(!startup); Render(preserveInteraction: true);
        }));
        if (_host.StartupNotice is { } notice) body.Children.Add(Wrapped(notice, 12, "Secondary"));
        body.Children.Add(SettingSwitch("update.auto", settings.AutoUpdateCheck, () =>
        {
            _host.SetAutoUpdateCheck(!settings.AutoUpdateCheck); Render(preserveInteraction: true);
        }));
        body.Children.Add(UpdateRow());
        var links = SoftUi.Columns([-1, -1.2, -1.55, -1], Quiet(Loc.Get("settings.roles"), () => OpenDivision(GuidePage.Settings)),
            Quiet(Loc.Get("guide.btn.tutorial"), () => Show(GuidePage.Apps)),
            Quiet(Loc.Get("guide.btn.aiSetup"), () => ShowPrompt(GuidePrompt.Kind.Setup)),
            Quiet(Loc.Get("tray.about"), () => Show(GuidePage.About)));
        links.Height = 30;
        links.Margin = new(0, 8, 0, 0);
        body.Children.Add(links);
        _primary = Finish;
        return (Loc.Get("settings.title"), "", body, Footer(null, null, Loc.Get("settings.done"), Finish));
    }

    // The version on the left says what is known; the one action beside it is either to look or to get the new version.
    private Grid UpdateRow()
    {
        var update = _host.Update; var found = update.Stage == UpdateStage.Available;
        var text = SoftUi.Text(update.Stage switch
        {
            UpdateStage.Checking => Loc.Get("update.checking"),
            UpdateStage.Latest => Loc.Format("update.latest", _version),
            UpdateStage.Available => Loc.Format("update.available", update.Newer!),
            UpdateStage.Failed => Loc.Get("update.failed"),
            _ => Loc.Format("update.current", _version)
        }, 14, "Text", found);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var action = Quiet(Loc.Get(found ? "update.get" : "update.check"), found ? () => OpenLink(PublicLinks.Download) : _host.CheckForUpdate);
        action.IsEnabled = update.Stage != UpdateStage.Checking; action.Opacity = action.IsEnabled ? 1 : .5;
        var row = AutoLast(SoftUi.Columns([-1, 0], text, action)); row.Height = 37;
        return row;
    }

    private static Grid SettingSwitch(string key, bool on, Action toggle)
    {
        var name = Loc.Get(key);
        var grid = AutoLast(SoftUi.Columns([-1, 0], SoftUi.Text(name, 14, "Text"), Switch(on, toggle, name)));
        grid.Height = 37;
        return grid;
    }

    internal void SettingsChanged(bool? desktop = null)
    {
        if (Page != GuidePage.Settings) return;
        if (desktop is { } state) _desktopActual = state;
        Render(preserveInteraction: true);
    }

    // Apps that can take a ready-made prompt, in the fixed order Claude, Codex, Nimbalyst; only the ones the user keeps.
    private static IReadOnlyList<GuideApp> Targets(GuideFacts facts) =>
        new[] { TargetApp.Claude, TargetApp.Codex, TargetApp.Nimbalyst }
            .Select(id => facts.Apps.FirstOrDefault(a => a.App.Id == id && a.App.Has(AppCapability.OpenLinks))).OfType<GuideApp>().ToArray();
    private (string, string, UIElement, UIElement) Prompt(GuideFacts facts)
    {
        var chosen = AppChoice.Initial(_host.Settings, _host.InstalledApps);
        var targets = Targets(facts).Where(a => chosen.Contains(a.App.Id)).ToArray(); var setup = _promptKind == GuidePrompt.Kind.Setup;
        GuideApp? host = setup || targets.Length == 0 ? null : targets[_skillHost % targets.Length];
        var use = CurrentUse(); var start = _host.Settings.DivisionStart;
        PromptText = setup ? GuidePrompt.Setup(facts, _version, _windows, _links.Docs)
            : GuidePrompt.Skill(host?.App.Id ?? TargetApp.None, use, start);
        // The text is shown exactly as it will be sent. Direct TextBlock: the address in it must not be shortened for privacy.
        var text = new TextBlock { Text = PromptText, FontSize = 12.5, LineHeight = 21, TextWrapping = TextWrapping.Wrap, Margin = new(14, 12, 14, 12) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Ink"); text.SetResourceReference(TextBlock.FontFamilyProperty, "UiFont");
        var scroll = _scroll = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        AutomationProperties.SetName(scroll, UiText.Safe(PromptText.Length > 80 ? PromptText[..80] : PromptText));
        var box = new Border { Child = scroll, CornerRadius = new(14), BorderThickness = new(.8), Background = Brushes.White, Height = 236 };
        box.SetResourceReference(Border.BorderBrushProperty, "Edge");
        var links = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var row = new Grid { Margin = new(4, 12, 4, 0) };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.Children.Add(Quiet(Loc.Get("guide.btn.back"), Back));
        if (!setup && targets.Length > 1) { var next = targets[(_skillHost + 1) % targets.Length].App.DisplayName; var q = Quiet(Loc.Format("guide.btn.switchHost", next), () => { _skillHost++; Render(); }); q.Margin = new(0, 0, 16, 0); links.Children.Add(q); }
        var direct = targets.Where(a => a.App.Id != TargetApp.Nimbalyst).ToArray(); var nim = targets.FirstOrDefault(a => a.App.Id == TargetApp.Nimbalyst);
        if (setup && direct.Length > 0 && nim is not null) { var q = Quiet(Loc.Format("guide.btn.copyFor", nim.App.DisplayName), () => Send(nim.App), "Accent"); q.Margin = new(0, 0, 16, 0); links.Children.Add(q); }
        links.Children.Add(Quiet(Loc.Get("guide.btn.copy"), Copy));
        Grid.SetColumn(links, 1); row.Children.Add(links);
        UIElement footer;
        string FirstLabel(GuideApp a) => a.App.Id == TargetApp.Nimbalyst ? Loc.Format("guide.btn.copyFor", a.App.DisplayName) : Loc.Format("guide.btn.openIn", a.App.DisplayName);
        if (!setup)
        {
            if (host is null) { _primary = Copy; footer = Footer(null, null, Loc.Get("guide.btn.copy"), Copy); }
            else { Action go = () => Send(host.App); _primary = go; footer = Footer(null, null, FirstLabel(host), go); }
        }
        else if (direct.Length > 0)
        {
            Action go = () => Send(direct[0].App); _primary = go;
            footer = Footer(direct.Skip(1).Select(a => (Loc.Format("guide.btn.openIn", a.App.DisplayName), (Action)(() => Send(a.App)))).ToArray(), FirstLabel(direct[0]), go);
        }
        else if (nim is not null) { Action go = () => Send(nim.App); _primary = go; footer = Footer(null, null, FirstLabel(nim), go); }
        else { _primary = Copy; footer = Footer(null, null, Loc.Get("guide.btn.copy"), Copy); }
        return (Loc.Get(setup ? "guide.btn.aiSetup" : "guide.btn.aiInstall"),
            Loc.Get(direct.Length == 0 || (!setup && host?.App.Id == TargetApp.Nimbalyst) ? "guide.sub.promptCopy" : "guide.sub.prompt"),
            SoftUi.Stack(box, row), footer);
    }
    private void Send(AppDefinition app) => Safe.Fire(async () =>
    {
        var result = await _host.OpenInAsync(app.Id, PromptText);
        if (result.Success) { _host.Status(result.Status); Finish(); } else { _notice = result.Status; Render(); }
    }, _host.Status);
    private void Copy() => Safe.Fire(async () => { await _host.CopyAsync(PromptText); _notice = Loc.Get("guide.copied"); Render(); }, _host.Status);
    private void OpenLink(string url) => Safe.Fire(() => _host.OpenLinkAsync(url), _host.Status);

    private (string, string, UIElement, UIElement) About()
    {
        var rows = new StackPanel();
        var copyright = SoftUi.Text(Loc.Get("guide.about.copyright"), 14, "Text", true);
        copyright.Height = 30;
        var credit = SoftUi.Text(Loc.Get("guide.about.credit"), 12, "Secondary");
        credit.Height = 30;
        rows.Children.Add(copyright);
        rows.Children.Add(credit);
        var line = SoftUi.Line(0, 0);
        line.Margin = new(0, 8, 0, 8);
        rows.Children.Add(line);

        Button Link(string label, string url) => Quiet(label, () => OpenLink(url));
        Grid Links(params UIElement[] links)
        {
            var row = SoftUi.Columns(links.Select(_ => 0d).ToArray(), links);
            foreach (var column in row.ColumnDefinitions) column.Width = GridLength.Auto;
            foreach (var link in links.OfType<FrameworkElement>().Skip(1)) link.Margin = new(14, 0, 0, 0);
            row.Height = 30;
            return row;
        }
        rows.Children.Add(Links(Link(Loc.Get("guide.about.website"), PublicLinks.Website),
            Link(Loc.Get("guide.about.github"), PublicLinks.Developer),
            Link(Loc.Get("guide.about.email"), PublicLinks.Contact)));
        var references = Links(Link(Loc.Get("guide.about.original"), PublicLinks.Original),
            Link(Loc.Get("guide.about.method"), PublicLinks.Policy),
            _links.Issues.Length > 0 ? Link(Loc.Get("guide.about.feedback"), _links.Issues) : new Border());
        references.Margin = new(0, 14, 0, 0);
        rows.Children.Add(references);
        var legal = Wrapped(Loc.Get("guide.about.legal") + " ", 11.5, "Secondary");
        var license = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(Loc.Get("guide.about.license")));
        license.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Accent");
        license.Click += (_, _) => _host.OpenLicense();
        legal.Inlines.Add(license);
        legal.Margin = new(0, 14, 0, 0);
        rows.Children.Add(legal);
        _primary = Finish;
        return (Loc.Get("app.name"), Loc.Format("guide.sub.about", _version), rows,
            Footer(null, null, Loc.Get("roles.done"), Finish));
    }
}

internal sealed class GuideWindow : Window
{
    private readonly Func<Rect> _workArea;
    private readonly Func<double, double, (double Left, double Top)>? _beside;
    private bool _byHost;
    internal GuideView View { get; }
    internal bool OpenedFromSettings { get; private set; }
    internal static bool ShouldActivate(bool automatic) => !automatic;
    internal GuideWindow(IGuideHost host, Func<Rect>? workArea = null, GuideLinks? links = null,
        Func<double, double, (double Left, double Top)>? beside = null)
    {
        _workArea = workArea ?? (() => SystemParameters.WorkArea);
        _beside = beside;
        Theme.Attach(this); Title = Loc.Get("app.name"); Width = GuideView.ShellWidth; SizeToContent = SizeToContent.Height; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; AllowsTransparency = true; Background = Brushes.Transparent; Topmost = true;
        View = new GuideView(host, links) { Finished = () => Close() };
        var content = new Grid(); content.Children.Add(new SoftSurface(View, "Shell", 32, new Thickness(11))); Content = content;
        PreviewKeyDown += (_, e) => { if (View.HandleKey(e.Key, Keyboard.FocusedElement as ButtonBase)) e.Handled = true; };
        MouseLeftButtonDown += (_, e) =>
        {
            var current = e.OriginalSource as DependencyObject;
            while (current is not null) { if (current is System.Windows.Controls.Primitives.ButtonBase || current is ScrollViewer || current is FrameworkElement { Cursor: not null }) return; current = VisualTreeHelper.GetParent(current); }
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        };
        Closed += (_, _) => { if (!_byHost && GuideFlow.Main.Contains(View.Page)) View.MarkSeen(); };
    }
    // The automatic first-run window never takes the focus from what the user is typing; opened from the menu it is a normal window.
    internal void Present(GuidePage page, bool automatic)
    {
        if (page == GuidePage.Division) View.OpenDivision(); else View.Show(page);
        var settings = page == GuidePage.Settings;
        OpenedFromSettings = settings;
        ShowActivated = ShouldActivate(automatic) && !settings;
        Title = View.Heading;
        if (!IsVisible || settings)
        {
            Measure(new Size(Width, double.PositiveInfinity));
            var work = _workArea();
            var location = settings && _beside is not null ? _beside(Width, DesiredSize.Height) :
                (work.Left + (work.Width - Width) / 2, work.Top + Math.Max(0, (work.Height - DesiredSize.Height) / 3));
            (Left, Top) = location;
            if (!IsVisible) Show();
        }
        if (ShowActivated) Activate();
    }
    internal void ReturnFocusOnClose(nint previous, Func<bool> ownsForeground, Action<nint> restore)
    {
        var shouldReturn = false;
        Closing += (_, _) => shouldReturn = previous != 0 && ownsForeground();
        Closed += (_, _) => { if (shouldReturn) restore(previous); };
    }

    internal void LanguageChanged() { View.Render(); Title = View.Heading; }
    internal void Refresh() => View.Refresh();
    internal void CloseFromHost() { _byHost = true; Close(); }
}

internal sealed class MainGuideHost(MainWindow panel) : IGuideHost
{
    public PanelSettings Settings => panel.Settings;
    public void SaveSettings(PanelSettings settings) => panel.SaveSettings(settings);
    public Task<RolesInstallResult?> ApplyRolesAsync(DivisionStartMode? mode) => panel.ApplyRolesAsync(mode);
    public void SetTheme(string theme) => panel.SetTheme(theme);
    public void SetLanguage(UiLanguage language) => panel.SetLanguage(language);
    public void OpenLicense() => Safe.Fire(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "LICENSE");
        if (!File.Exists(path)) { panel.SetStatus(Loc.Get("guide.about.licenseMissing")); return Task.CompletedTask; }
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe")
        {
            ArgumentList = { path }, UseShellExecute = false
        });
        return Task.CompletedTask;
    }, panel.SetStatus);
    public void ApplyAppChoice(IReadOnlyCollection<TargetApp> selected) => panel.ApplyAppChoice(selected);
    public IReadOnlyList<AppDefinition> InstalledApps => panel.Apps.Installed;
    public bool DesktopIconOn => panel.DesktopIcon() == DesktopIconState.On;
    public bool? SetDesktopIcon(bool enabled) => panel.SetDesktopIcon(enabled);
    public void ApplyPlace(bool? desktopIcon, bool? taskbarIcon) => panel.ApplyPlace(desktopIcon, taskbarIcon);
    public GuideFacts Facts() => panel.BuildGuideFacts();
    public bool StartupEnabled => panel.StartupRegistration() == StartupRegistrationState.Current;
    public string? StartupNotice => panel.StartupRegistration() == StartupRegistrationState.Elsewhere ? Loc.Get("tray.startupElsewhere") : null;
    public void SetStartup(bool enabled) => panel.SetStartup(enabled);
    public void TurnOnUsage() => panel.ConfigureClaudeStatusline();
    public void Recheck() => panel.Recheck();
    public Task<OpenResult> OpenInAsync(TargetApp app, string text) => panel.OpenPrompt(app, text);
    public Task CopyAsync(string text) => panel.CopyText(text);
    public Task OpenLinkAsync(string link) => panel.OpenLink(link);
    public void Status(string text) => panel.SetStatus(text);
    public UpdateState Update => panel.Updates.State;
    public void CheckForUpdate() => Safe.Fire(() => panel.Updates.CheckAsync());
    public void SetAutoUpdateCheck(bool enabled) => panel.SetAutoUpdateCheck(enabled);
}
