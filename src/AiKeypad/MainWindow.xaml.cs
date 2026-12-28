using System.Windows.Controls;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Collections.Immutable;

namespace AiKeypad;

public partial class MainWindow : Window, IDisposable
{
    private static readonly TimeSpan DetectionInterval = TimeSpan.FromSeconds(60);
    private readonly AppAvailability _apps = new();
    private readonly IReadOnlyList<AppDefinition> _configuredApps;
    private IReadOnlyList<AppDefinition> _catalog;
    private readonly DispatcherTimer _appTimer, _clockTimer;
    private long _lastAppScan;
    private bool _scanningApps, _pendingAppScan;
    private string? _startupNotice;
    private readonly WindowsForeground _foreground;
    private readonly ActionRunner _runner;
    private readonly PanelView _view = new();
    private readonly PanelWindowState _windowState;
    private readonly ConversationService _conversations;
    private readonly ProjectCatalog _projects;
    private SharedWork? _work;
    private Task _workTransition = Task.CompletedTask;
    private readonly QuotaService _quota;
    private readonly QuotaRefreshService _quotaRefresh;
    private readonly OpenActionService _open;
    private bool _returningFocus;
    internal bool RolesBusy { get; private set; }
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RenderQueue _renders;
    private CancellationTokenSource? _projectPolling, _statusLifetime;
    private TargetTracker? _tracker;
    private Target _displayed;
    private nint _handle;
    private HwndSource? _source;
    private bool _disposed, _initialized;
    private readonly ApprovalClicks _clicks = new();
    private readonly ApprovalGuard _guard;
    private WorkMonitorWindow? _monitor;
    private LauncherWindow? _launcher;
    private GuideWindow? _guide;
    private readonly DesktopActions _desktop = new();
    internal UpdateCheck Updates { get; } = new(UpdateCheck.Current, UpdateCheck.AskGitHubAsync);
    private readonly MicroStartupRegistration _startup = new();
    private readonly SettingsStore _settingsStore = SettingsStore.Default;
    private bool _settingsSaveNotice;
    private PixelRect _savedPosition;
    private readonly PanelAnchor _anchor = new();
    private bool _fitting, _reflowing;
    internal PanelSettings Settings { get; private set; }
    internal IEnumerable<Conversation> RecentConversations => _conversations.Current.Recent.Where(c => _apps.Has(c.App, AppCapability.Conversations));
    internal AppAvailability Apps => _apps;
    public Action? ShowMenu { get; set; }
    internal Action? ExitRequested { get; set; }
    internal bool IsPresented => _windowState.Presented;
    public MainWindow()
    {
        _windowState = new(this, () => Settings is { TaskbarIcon: true });
        Settings = _settingsStore.Load();
        Loc.Choose(Loc.ParseStored(Settings.Language)); InitializeComponent(); Width = PanelView.ShellWidth; Title = Loc.Get("app.name"); Loc.Changed += LanguageChanged; Theme.Attach(this); Theme.Apply(Settings.Theme); _renders = new(Dispatcher, RenderPanel);
        _configuredApps = AppCatalog.LoadOverrides(Path.Combine(AppPaths.Root, "apps.json"), out var appsNotice);
        _catalog = AppCatalog.WithManual(_configuredApps, Settings.ManualAppPaths);
        _view.Apps = _apps.Visible;
        _apps.Changed += ApplicationsChanged;
        _appTimer = new(DispatcherPriority.Background, Dispatcher);
        _appTimer.Tick += (_, _) => RequestAppScan();
        // Only the "3 minutes ago" texts depend on it; an unchanged panel skips the drawing.
        _clockTimer = new(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => { if (IsPresented) _renders.Request(); }, Dispatcher);
        _foreground = new(path => AppDetector.Windows.Identify(_apps.Visible, path)?.Id ?? TargetApp.None);
        _conversations = ConversationService.CreateDefault(app => _apps.Has(app, AppCapability.Conversations));
        _projects = ProjectCatalog.CreateDefault(app => _apps.Has(app, AppCapability.Projects));
        var labels = Labels.Load(Path.Combine(AppContext.BaseDirectory, "labels.json"), out var labelsNotice);
        _runner = new(_foreground, new WindowsInput(), new WindowsButtons(), labels, describe: _apps.Find); _runner.BecameIdle += RunnerIdle;
        _open = new(_desktop, _conversations, app => _apps.Has(app, AppCapability.OpenLinks), NimbalystProjectPathAsync);
        _quota = QuotaService.CreateDefault(Settings, includesApp: app => _apps.Has(app, AppCapability.Quota));
        _quotaRefresh = new(_quota);
        _guard = CreateApprovalGuard(new WindowsDocuments(),
            token => _conversations.ReadOnceAsync(token).GetAwaiter().GetResult());
        _view.State.Collapsed = Settings.ConversationsCollapsed;
        _view.DivisionEnabled = Settings.Division;
        _view.RunApproval = RunApproval; _view.VerifyApproval = VerifyApproval;
        _view.OpenNewChat = app => Safe.Observe(async () =>
        {
            if (!_disposed && _apps.Has(app, AppCapability.OpenLinks) &&
                await OpenNewChatAsync(app, _open, _desktop, _foreground, _runner, _lifetime.Token) is { } status &&
                !_disposed) SetStatus(status);
        }, SetStatus);
        _view.RunPresentation = change => Safe.Fire(() => ChangePresentationAsync(change), SetStatus);
        _view.ForegroundHandle = WindowsForeground.GetForegroundWindow; _view.Settings = ToggleSettings; _view.OpenConversation = OpenConversation; _view.OpenProject = p => Safe.Fire(async () => SetStatus((await _open.OpenProjectAsync(p.App, "", p)).Status), SetStatus);
        _view.Launcher = ShowLauncher; _view.Work = ShowWork; _view.RefreshQuota = () => Safe.Fire(RefreshQuotaAsync, SetStatus);
        _view.Minimize = () => _windowState.Minimize(SavePosition);
        _view.ClosePanel = () => ExitRequested?.Invoke();
        _view.PresentationChanged = PresentationChanged; _view.Resized = () => Fit();
        ContentHost.Children.Add(new SoftSurface(_view, "Shell", 32, PanelView.ShellPadding));
        _conversations.Changed += ConversationChanged; _conversations.Notice += SetStatusFromWorker; _projects.Changed += ProjectsChanged; _projects.Notice += SetStatusFromWorker;
        _quota.Changed += QuotaChanged;
        Updates.Changed += UpdateChanged;
        AttachWork();
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle; NonActivatingWindow.ApplyNoActivateStyle(_handle);
            _source = HwndSource.FromHwnd(_handle); _source?.AddHook(WindowMessage);
            var saved = PositionStore.Load(); var scale = VisualTreeHelper.GetDpi(this); _anchor.Place(saved.Left, saved.Top); Left = saved.Left / scale.DpiScaleX; Top = saved.Top / scale.DpiScaleY; Fit();
            _savedPosition = saved;
        };
        IsVisibleChanged += (_, _) => { if (_initialized) { _windowState.SyncTaskbar(); PresentationChanged(); } };
        StateChanged += (_, _) => WindowStateChanged();
        LocationChanged += (_, _) =>
        {
            _view.CloseNewChatMenu();
            if (!_fitting && !_reflowing && _handle != 0 && IsVisible && !_windowState.Minimized) _anchor.Observe(NonActivatingWindow.Bounds(_handle));
        };
        Closing += (_, _) => Dispose(); RenderPanel();
        _settingsSaveNotice = _settingsStore.ReadFailed;
        _startupNotice = _settingsSaveNotice ? Loc.Get("main.settingsNotSaved") : appsNotice ?? labelsNotice;
    }
    internal static ApprovalGuard CreateApprovalGuard(IWindowDocuments documents,
        Func<CancellationToken, ConversationSnapshot> fresh) => new(documents, fresh);

    public void InitializePanel()
    {
        _initialized = true; _ = new WindowInteropHelper(this).EnsureHandle();
        try { _tracker = new(Dispatcher, _foreground); _tracker.Changed += ForegroundChanged; ForegroundChanged(_tracker.Current); }
        catch (System.ComponentModel.Win32Exception) { UpdateTarget(_foreground.Read()); SetStatus(Loc.Get("main.noForegroundHook")); }
        if (!_scanningApps) RequestAppScan();
        PresentationChanged();
        Updates.SetAutomatic(Settings.AutoUpdateCheck, TimeSpan.FromSeconds(20));
    }
    private void ForegroundChanged(Target target)
    {
        var newWindow = target.Handle != _displayed.Handle || target.ImagePath != _displayed.ImagePath;
        _view.NewChatForegroundChanged();
        UpdateTarget(target);
        if (newWindow) RequestAppScan();
    }
    private void RequestAppScan()
    {
        if (_disposed) return;
        _appTimer.Stop();
        _pendingAppScan = true;
        if (!_scanningApps) Safe.Fire(ScanAppsAsync, SetStatus);
    }
    private async Task ScanAppsAsync()
    {
        _scanningApps = true;
        try
        {
            while (_pendingAppScan && !_disposed)
            {
                _pendingAppScan = false;
                _lastAppScan = Environment.TickCount64;
                var catalog = _catalog;
                var path = _displayed.ImagePath;
                var result = await Task.Run(() => AppDetector.Windows.Scan(catalog, path));
                if (!_disposed && !_pendingAppScan && !_apps.ApplyDetected(result, Settings))
                    _guide?.Refresh(); // An installed app can stay hidden in the panel.
            }
            if (!_disposed) _ = _quotaRefresh.StartAsync();
        }
        finally { _scanningApps = false; ScheduleAppScan(); }
    }
    private void ScheduleAppScan()
    {
        _appTimer.Stop();
        if (_disposed || !IsVisible || _scanningApps) return;
        _appTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1,
            DetectionInterval.TotalMilliseconds - (Environment.TickCount64 - _lastAppScan)));
        _appTimer.Start();
    }
    private void ApplicationsChanged()
    {
        _view.Apps = _apps.Visible;
        ShowConversations(_conversations.Current);
        ShowProjects(_projects.Current);
        ShowQuotas(_quota.Current);
        _work?.Service.ApplicationsChanged();
        _launcher?.ApplicationsChanged(); _guide?.Refresh();
        UpdateTarget(_displayed);
        var token = _lifetime.Token;
        _ = BackgroundPoll.Run(() => _quota.ReadAsync(token), token);
        if (_windowState.KeepReading || _launcher?.IsVisible == true)
        {
            _ = BackgroundPoll.Run(() => _projects.RefreshAsync(token), token);
            _ = BackgroundPoll.Run(() => _conversations.ReadOnceAsync(token), token);
        }
    }
    internal void ToggleApplication(AppDefinition app)
    {
        var show = _apps.Find(app.Id) is null;
        SaveSettings(Settings with { AppVisibility = Settings.AppVisibility.SetItem(app.Id.Id, show) });
        _apps.ApplyDetected(null, Settings);
    }
    internal void AddCurrentApplication()
    {
        var path = _displayed.ImagePath;
        if (AppDetector.Windows.Identify(_catalog, path) is { } existing)
        {
            SaveSettings(Settings with { AppVisibility = Settings.AppVisibility.SetItem(existing.Id.Id, true) });
            _apps.ApplyDetected(null, Settings);
        }
        else
        {
            if (AppCatalog.ManualRefusal(path) is { } reason) { SetStatus(reason); return; }
            SaveSettings(Settings with { ManualAppPaths = Settings.ManualAppPaths.Add(Path.GetFullPath(path!)) });
            _catalog = AppCatalog.WithManual(_configuredApps, Settings.ManualAppPaths);
        }
        RequestAppScan();
    }
    private void Dispatch(Action action) { if (!_disposed && !Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(() => { if (!_disposed) action(); }); }
    private void ShowConversations(ConversationSnapshot s)
    {
        _view.Conversations = s.Visible.Where(c => _apps.Has(c.App, AppCapability.Conversations)).ToImmutableArray();
        _view.Recent = s.Recent.Where(c => _apps.Has(c.App, AppCapability.Conversations)).ToImmutableArray();
        _view.PendingCount = s.AskCounts.Where(pair => _apps.Has(pair.Key, AppCapability.Conversations)).Sum(pair => pair.Value.Pending);
        RenderWork();
    }
    private void ShowProjects(ProjectSnapshot s) =>
        _view.Projects = s.Projects.Where(p => _apps.Has(p.App, AppCapability.Projects)).ToImmutableArray();
    private void ShowQuotas(QuotaSnapshot s) =>
        _view.Quotas = s with { Accounts = s.Accounts.Where(a => _apps.Has(a.App, AppCapability.Quota)).ToImmutableArray() };

    private async Task RefreshQuotaAsync()
    {
        _view.RefreshingQuota = true;
        try
        {
            var result = await _quotaRefresh.RefreshNowAsync();
            if (_disposed) return;
            ShowQuotas(result.Snapshot);
            if (_view.CanRefreshQuota) SetStatus(result.Status(_apps.Visible));
        }
        finally { _view.RefreshingQuota = false; }
    }
    private void ConversationChanged(ConversationSnapshot s) => Dispatch(() =>
    { ShowConversations(s); _launcher?.RefreshRecommendations(); _guide?.Refresh(); _renders.Request(); });
    private void ProjectsChanged(ProjectSnapshot s) => Dispatch(() =>
    { ShowProjects(s); _launcher?.RefreshRecommendations(); _renders.Request(); });
    private void QuotaChanged(QuotaSnapshot s) => Dispatch(() => { ShowQuotas(s); _guide?.Refresh(); _renders.Request(); if (s.Notice is not null) SetStatus(s.Notice); });
    private void WorkChanged() => Dispatch(() =>
    {
        // The first time any task shows a second executor is remembered; the "how to divide work" reminder is for people who never had one.
        if (!Settings.DivisionSeen && _work is { } work && WorkModeRules.HasDivision(work.Groups))
            SaveSettings(Settings with { DivisionSeen = true });
        RenderWork(); _renders.Request();
    });
    private void RenderWork()
    {
        _view.Groups = _work?.ForPanel(RecentConversations) ?? [];
    }
    private void AttachWork()
    {
        var work = _work = new(new(WorkMonitorPaths.ForRouting(Settings.RoutingLogPath), progressOnly: !Settings.Division,
            includesApp: app => _apps.Has(app, AppCapability.Dispatch)));
        work.Changed += WorkChanged;
        work.SetPanel(_initialized && IsPresented, _view.State.Expanded is not null);
    }
    internal void ToggleDivision() => ChangeRolesFromMenu(Settings.Division ? null : Settings.DivisionStart);
    // The switch takes effect at once (settings, round key, collection services); the stop of the old collector finishes in the background.
    internal void SetDivision(bool enabled) => Safe.Fire(async () =>
    {
        if (Settings.Division == enabled) return;
        SaveSettings(Settings with { Division = enabled });
        _view.DivisionEnabled = enabled;
        _monitor?.Close();
        _guide?.Refresh();
        var previous = _work;
        _work = null;
        if (previous is not null) previous.Changed -= WorkChanged;
        RenderWork();
        RenderPanel();
        var stopping = _workTransition = StopWorkAsync(_workTransition, previous);
        await stopping;
        if (!_disposed && ReferenceEquals(_workTransition, stopping)) AttachWork();
    }, SetStatus);

    private static async Task StopWorkAsync(Task pending, SharedWork? work)
    {
        await pending.ConfigureAwait(false);
        if (work is not null) await work.DisposeAsync().ConfigureAwait(false);
    }
    internal void SetAutoUpdateCheck(bool enabled)
    {
        SaveSettings(Settings with { AutoUpdateCheck = enabled });
        Updates.SetAutomatic(enabled);
    }
    private void UpdateChanged()
    {
        if (_disposed) return;
        _view.NewVersion = Updates.State.Newer?.ToString();
        RenderPanel(); _guide?.View.SettingsChanged();
    }
    private void SetStatusFromWorker(string text) => Dispatch(() => SetStatus(text));
    internal void SaveSettings(PanelSettings settings)
    {
        Settings = settings;
        if (_settingsStore.TrySave(settings)) _settingsSaveNotice = false;
        else ShowSaveNotice();
        _guide?.View.SettingsChanged();
    }
    internal void ShowSaveNotice()
    {
        if (_settingsSaveNotice) return;
        _settingsSaveNotice = true;
        SetStatus(Loc.Get("main.settingsNotSaved"));
    }
    internal void SetLanguage(UiLanguage choice)
    {
        SaveSettings(Settings with { Language = Loc.StoredName(choice) });
        Loc.Choose(choice);
    }
    // Every open window, the menus and the tooltips take the new language at once; drafts, selection and expansion stay.
    private void LanguageChanged() => Dispatch(() =>
    {
        Title = Loc.Get("app.name");
        _statusLifetime?.Cancel(); _view.Notice = "";
        RenderPanel(); Fit();
        _monitor?.LanguageChanged(); _launcher?.LanguageChanged(); _guide?.LanguageChanged();
        var token = _lifetime.Token;
        _ = BackgroundPoll.Run(() => _conversations.ReadOnceAsync(token), token);
        _ = BackgroundPoll.Run(() => _projects.RefreshAsync(token), token);
    });
    internal void SetTheme(string id) { Motion.ChangeTheme(id); SaveSettings(Settings with { Theme = Theme.Current.Id }); }
    private void PresentationChanged()
    {
        if (!_initialized || _disposed) return;
        _view.AnimateQuotaRefresh = IsPresented;
        if (!IsPresented) { _view.CloseApproval(); _view.CloseNewChatMenu(); }
        ScheduleAppScan();
        SaveSettings(Settings with { ConversationsCollapsed = _view.State.Collapsed });
        _conversations.SetPresentation(_windowState.KeepReading, true);
        _quotaRefresh.SetVisible(_windowState.KeepReading);
        _work?.SetPanel(IsPresented, _view.State.Expanded is not null);
        _projectPolling?.Cancel(); _projectPolling = null;
        if (IsPresented && _view.State.Projects)
        {
            var cancel = _projectPolling = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!cancel.IsCancellationRequested)
                    {
                        await BackgroundPoll.Run(() => _projects.RefreshAsync(cancel.Token), cancel.Token);
                        Dispatch(() => { if (IsPresented && _view.State.Projects) RenderPanel(); });
                        await Task.Delay(TimeSpan.FromSeconds(8), cancel.Token);
                    }
                }
                catch (OperationCanceledException) { }
                finally { cancel.Dispose(); }
            });
        }
       
    }
    private void RenderPanel() { if (!_disposed && !_windowState.Minimized) _view.Render(); }

    private void WindowStateChanged()
    {
        if (_disposed) return;
        if (IsPresented)
        {
            ShowConversations(_conversations.Current);
            ShowProjects(_projects.Current);
            ShowQuotas(_quota.Current);
        }
        PresentationChanged();
        if (!IsPresented) return;
        RenderPanel();
        // Change the taskbar style after WPF has finished processing the native restore.
        Dispatch(() =>
        {
            if (!IsPresented) return;
            _windowState.SyncTaskbar();
            Fit();
            NonActivatingWindow.ShowWithoutActivation(_handle);
        });
    }

    internal void TogglePanel() => _windowState.Toggle(ShowPanel);
    internal void RestoreMinimizedPanel() { if (_windowState.Minimized) ShowPanel(); }
    internal void RevealPanel() => _windowState.Reveal(ShowPanel);
    internal void SetTaskbarIcon(bool on) { if (Settings.TaskbarIcon != on) SaveSettings(Settings with { TaskbarIcon = on }); _windowState.SyncTaskbar(); }
    internal void ShowPanelWithKeyboard()
    {
        _keyboardOpening = Environment.TickCount64;
        ShowPanel();
        if (Activate()) _view.FocusTitleBar();
    }

    // The window the keys were aimed at before the panel was activated; the foreground goes back to it. The keys' target itself is never changed here.
    private nint ReturnTarget() => _displayed.Handle != _handle ? _displayed.Handle : 0;
    private long _keyboardOpening = -10_000, _shownAt = -10_000;
    private const long KeyboardGraceMs = 1000;
    public void ShowPanel()
    {
        if (_disposed) return;
        _shownAt = Environment.TickCount64;
        _windowState.Restore();
        Fit();
        if (!IsVisible) { Show(); Motion.Fade(this); }
        NonActivatingWindow.ShowWithoutActivation(_handle);
        if (_startupNotice is { } notice) { _startupNotice = null; SetStatus(notice); }
    }
    public void SetStatus(string text)
    {
        _statusLifetime?.Cancel(); var cancel = _statusLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _view.Notice = UiText.Safe(text); RenderPanel(); _ = RestoreStatus(cancel);
    }
    private async Task RestoreStatus(CancellationTokenSource cancel)
    {
        try { await Task.Delay(4000, cancel.Token); if (!_disposed) { _view.Notice = ""; RenderPanel(); } }
        catch (OperationCanceledException) { } finally { cancel.Dispose(); if (ReferenceEquals(cancel, _statusLifetime)) _statusLifetime = null; }
    }
    private void UpdateTarget(Target target)
    { _displayed = target; _view.Target = ActionTarget(); _view.Busy = _runner.IsBusy; RenderPanel(); }
    private Target ActionTarget() => _displayed with
    {
        App = AppDetector.Windows.Identify(_apps.Visible, _displayed.ImagePath)?.Id ?? TargetApp.None
    };
    internal static async Task<string?> OpenNewChatAsync(TargetApp app, OpenActionService open, IDesktopActions desktop,
        IForeground foreground, ActionRunner runner, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (app == TargetApp.Claude || app == TargetApp.Codex)
            return (await open.OpenProjectAsync(app, "")).Status;
        if (app != TargetApp.Nimbalyst) return Loc.Get("open.unavailable");

        var target = foreground.Read();
        if (!target.IsValid || target.App != app)
        {
            if (!await desktop.FocusExistingAsync(app)) return Loc.Get("open.noNimWindow");
            var deadline = Environment.TickCount64 + 400;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                target = foreground.Read();
                if (target.IsValid && target.App == app) break;
                await Task.Delay(15, cancellation);
            } while (Environment.TickCount64 < deadline);
            if (!target.IsValid || target.App != app) return Loc.Get("open.noNimWindow");
        }
        cancellation.ThrowIfCancellationRequested();
        return await runner.RunAsync(target, KeyAction.NewSession);
    }

    private async Task ChangePresentationAsync(Action change)
    {
        if (await PrepareActionAsync(ActionTarget())) change();
    }

    private async Task<bool> PrepareActionAsync(Target target)
    {
        if (_disposed || _returningFocus) return false;
        if (!WindowsForeground.IsOwnWindow(WindowsForeground.GetForegroundWindow())) return true;
        _returningFocus = true;
        try
        {
            var confirmed = await ConfirmActionForegroundAsync(target, _foreground, WindowsForeground.IsOwnWindow,
                TaskbarSource.ReturnForeground, _lifetime.Token);
            if (_disposed) return false;
            if (confirmed && ActionTarget() == target) return true;
            SetStatus(ActionOutcome.Of(ActionOutcome.TargetChanged).Text);
            return false;
        }
        finally { _returningFocus = false; }
    }

    internal static async Task<bool> ConfirmActionForegroundAsync(Target target, IForeground foreground,
        Func<nint, bool> isOwnWindow, Action<nint> restore, CancellationToken token)
    {
        if (!target.IsValid || token.IsCancellationRequested) return false;
        var current = foreground.Read();
        if (!isOwnWindow(current.Handle)) return current == target;
        var deadline = Environment.TickCount64 + 400;
        restore(target.Handle);
        while (!token.IsCancellationRequested && Environment.TickCount64 < deadline)
        {
            current = foreground.Read();
            if (current == target) return Environment.TickCount64 < deadline;
            if (!isOwnWindow(current.Handle) && current.Handle != 0) return false;
            await Task.Delay(15);
        }
        return false;
    }

    private async Task<bool> VerifyApproval(Conversation conversation, Target target, CancellationToken cancellation)
    {
        if (!PanelPresentation.CanApprove(conversation, target) || _foreground.Read() != target) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        try
        {
            var reason = await Task.Run(() => CheckInlineApproval(conversation, target, token), token).WaitAsync(token);
            return reason is null && !token.IsCancellationRequested && _foreground.Read() == target;
        }
        catch (OperationCanceledException) { return false; }
    }

    private void RunApproval(KeyAction action, Conversation conversation, Target target) =>
        Safe.Fire(() => RunApprovalAsync(action, conversation, target), SetStatus);

    private async Task RunApprovalAsync(KeyAction action, Conversation conversation, Target target)
    {
        if (!PanelPresentation.CanApprove(conversation, target) || ActionTarget() != target ||
            !await PrepareActionAsync(target) || _foreground.Read() != target) return;
        if (!_clicks.TryBegin(DateTimeOffset.UtcNow)) return;
        ActionOutcome? result = null;
        try
        {
            _view.ApprovalSent();
            _view.Busy = true; RenderPanel();
            result = await _runner.RunDetailedAsync(target, action, token => CheckInlineApproval(conversation, target, token));
        }
        finally { _clicks.End(DateTimeOffset.UtcNow); }
        if (_disposed) return;
        _view.Busy = _runner.IsBusy; RenderPanel();
        if (result is { } done) SetStatus(done.Text);
    }
    private string? CheckInlineApproval(Conversation conversation, Target target, CancellationToken token)
    {
        var reason = _guard.Check(conversation, target, token);
        if (reason is not null) return reason;
        var snapshot = _conversations.Current;
        return snapshot.Recent.Any(c => c.Key == conversation.Key && c.RawAsk?.Kind == AskKind.Approval)
            ? null : ApprovalGuard.UnknownConversation;
    }

    private void RunnerIdle() => Dispatch(() => UpdateTarget(_displayed));
    private void OpenConversation(Conversation c) => Safe.Fire(() => OpenConversationAsync(c), SetStatus);
    private async Task OpenConversationAsync(Conversation c)
    {
        var result = await _open.OpenConversationAsync(c);
        if (!_disposed && result.Status.Length > 0) SetStatus(result.Status);
    }
    private async Task<string?> NimbalystProjectPathAsync(string id)
    {
        var projects = await _projects.RefreshAsync(_lifetime.Token);
        var matches = projects.Projects.Where(p => p.App == TargetApp.Nimbalyst &&
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Path : null;
    }

    internal void OpenConversationKey(string key) { var c = RecentConversations.FirstOrDefault(c => c.Key == key); if (c is not null) OpenConversation(c); else SetStatus(Loc.Get("main.noChat")); }
    internal void ShowWork(string? key = null)
    {
        if ((!Settings.Division && key is null) || _work is not { } work) return;
        if (_monitor?.IsOpen == true && key is null) { _monitor.Dismiss(); return; }
        if (_monitor is null) { _monitor = new(work, this); _monitor.Closed += (_, _) => _monitor = null; }
        _monitor.Present(key);
    }

    // ---- tutorial, About and what they need ----
    private void ToggleSettings()
    {
        if (_guide?.OpenedFromSettings == true && _guide.IsVisible) { _guide.CloseFromHost(); return; }
        ShowGuide(false, GuidePage.Settings);
    }

    internal void ShowGuide(bool automatic = false, GuidePage page = GuidePage.Apps)
    {
        if (_disposed) return;
        if (_guide is null)
        {
            _guide = new(new MainGuideHost(this), () => WorkArea(), beside: (width, height) =>
                WindowPlacement.Beside(Left, Top, Width, width, height, WorkArea()));
            var before = WindowsForeground.GetForegroundWindow();
            var previous = WindowsForeground.IsOwnWindow(before) ? ReturnTarget() : before;
            _guide.ReturnFocusOnClose(previous,
                () => !_disposed && WindowsForeground.IsOwnWindow(WindowsForeground.GetForegroundWindow()),
                TaskbarSource.ReturnForeground);
            _guide.Closed += (_, _) => _guide = null;
        }
        _guide.Present(page, automatic);
        if (page == GuidePage.Settings) return;
        var token = _lifetime.Token;
        _ = BackgroundPoll.Run(() => _conversations.ReadOnceAsync(token), token);
    }
    // The first tutorial page: only the three apps are written; added apps and the other settings stay. The lists follow at once.
    internal void ApplyAppChoice(IReadOnlyCollection<TargetApp> selected)
    {
        SaveSettings(AppChoice.Apply(Settings, selected));
        _apps.ApplyDetected(null, Settings);
    }
    private DesktopShortcut Desktop() => new(DesktopShortcut.RealDesktop, Environment.ProcessPath ?? "");
    internal DesktopIconState DesktopIcon() => Environment.ProcessPath is null ? DesktopIconState.Off : Desktop().State();
    internal bool? SetDesktopIcon(bool on)
    {
        if (Environment.ProcessPath is null) return null;
        var shortcut = Desktop();
        var result = on ? shortcut.Create() : shortcut.Remove();
        if (result == DesktopIconResult.NameTaken) SetStatus(Loc.Get("desktop.exists")); else if (result == DesktopIconResult.OtherKept) SetStatus(Loc.Get("desktop.other")); else if (result == DesktopIconResult.Failed) SetStatus(Loc.Get("desktop.failed"));
        bool? actual = result switch
        {
            DesktopIconResult.Failed => null, DesktopIconResult.NameTaken => false,
            DesktopIconResult.OtherKept => true, _ => on
        };
        _guide?.View.SettingsChanged(actual);
        return actual;
    }
    internal void ApplyPlace(bool? desktopIcon, bool? taskbarIcon) { if (desktopIcon is { } d) SetDesktopIcon(d); if (taskbarIcon is { } t) SetTaskbarIcon(t); }
    internal async Task<RolesInstallResult?> ApplyRolesAsync(DivisionStartMode? mode, bool installMissing = true)
    {
        if (RolesBusy) return null;
        RolesBusy = true;
        var selected = AppChoice.Initial(Settings, Apps.Installed);
        try
        {
            var result = await Task.Run(() => new RolesInstaller(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Path.Combine(AppContext.BaseDirectory, "skills"), RolesInstaller.NodeAvailable).Apply(selected, mode, installMissing));
            if (_disposed) return null;
            if (result.Errors.Count == 0 && (!installMissing || mode is null || result.Succeeded))
            {
                if (mode is { } start) SaveSettings(Settings with { DivisionStart = start });
                SetDivision(mode is not null);
            }
            return result;
        }
        finally { RolesBusy = false; _guide?.Refresh(); }
    }

    internal void SetDivisionStart(DivisionStartMode mode) => ChangeRolesFromMenu(mode);

    private void ChangeRolesFromMenu(DivisionStartMode? mode) => Safe.Fire(async () =>
    {
        var result = await ApplyRolesAsync(mode, installMissing: false);
        if (result is null) return;
        if (result.Errors.Count > 0) SetStatus(result.Message);
        else if (result.Skipped > 0) SetStatus(Loc.Get("roles.installFromSettings"));
        else if (result.NeedsNode) SetStatus(Loc.Get("roles.node"));
    }, SetStatus);
    internal void ShowAbout() => ShowGuide(false, GuidePage.About);
    internal GuideFacts BuildGuideFacts() => GuideFacts.Build(_apps.Visible, _conversations.Current, _quota.Current, _conversations.HasRead, ClaudeStatuslineSettings.Default.IsInstalled);
    internal StartupRegistrationState StartupRegistration()
    {
        try { return _startup.State(); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { return StartupRegistrationState.Off; }
    }
    internal void SetStartup(bool enabled)
    {
        try { _startup.SetEnabled(enabled); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException) { SetStatus(Loc.Get("tray.startupUpdateFailed")); }
        _guide?.View.SettingsChanged();
    }
    internal void Recheck()
    {
        RequestAppScan();
        var token = _lifetime.Token;
        _ = BackgroundPoll.Run(() => _conversations.ReadOnceAsync(token), token);
    }
    internal Task<OpenResult> OpenPrompt(TargetApp app, string text) => _open.OpenPrefilledAsync(app, text, _apps.Find(app)?.DisplayName ?? app.ToString());
    internal Task CopyText(string text) => _desktop.CopyTextAsync(text);
    internal Task OpenLink(string link) => _desktop.OpenLinkAsync(link);
    internal bool IsProgress => _view.ProgressMode;
    internal bool ShowSkillHint => GuideFlow.ShowSkillHint(Settings, SkillDetector.Default.IsInstalled());

    internal StatuslineMenu ClaudeQuotaMenu() => ClaudeStatuslineSettings.Default.Menu(Environment.ProcessPath,
        _apps.Has(TargetApp.Claude, AppCapability.Quota));

    internal void ConfigureClaudeStatusline(bool repair = false)
    {
        var service = ClaudeStatuslineSettings.Default;
        var executable = Environment.ProcessPath;
        var menu = service.Menu(executable, _apps.Has(TargetApp.Claude, AppCapability.Quota));
        if (!menu.Visible || (repair && !menu.Repair)) return;
        var title = Loc.Get(repair ? "claude.repair" : menu.Installed ? "claude.restore" : "claude.title");
        if (menu.RecoveryMissing)
        {
            System.Windows.MessageBox.Show(Loc.Get("claude.recoveryMissing"), title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var explanation = Loc.Get(menu.Installed ? "claude.explainOff" : "claude.explainOn");
        if (!repair && System.Windows.MessageBox.Show(explanation,
            title, MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        var result = repair && executable is not null ? service.Repair(executable) : menu.Installed ? service.Disable()
            : executable is not null ? service.Enable(executable, ClaudeStatuslineSettings.FindGitBash()) : StatuslineChange.Unavailable;
        var status = result switch
        {
            StatuslineChange.Changed when repair => Loc.Get("claude.repaired"),
            StatuslineChange.Changed when menu.Installed => Loc.Get("claude.restored"),
            StatuslineChange.Changed => Loc.Get("claude.enabled"),
            StatuslineChange.Conflict => Loc.Get("claude.conflict"),
            StatuslineChange.RecoveryMissing => Loc.Get("claude.recoveryMissing"),
            _ => Loc.Get("claude.unavailable")
        };
        System.Windows.MessageBox.Show(status, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }
    internal void ShowLauncher(bool newProject = false)
    {
        if (newProject && !_apps.Has(TargetApp.Nimbalyst, AppCapability.NewProject)) return;
        if (_launcher is null)
        {
            _launcher = new(_projects, _conversations, _quota, _open, this, _apps.Visible);
            _launcher.Closed += (_, _) => _launcher = null;
        }
        _launcher.Present(newProject);
    }
    internal Rect WorkArea()
    {
        var dpi = VisualTreeHelper.GetDpi(this); var bounds = System.Windows.Forms.Screen.FromHandle(_handle).WorkingArea;
        return new(bounds.Left / dpi.DpiScaleX, bounds.Top / dpi.DpiScaleY, bounds.Width / dpi.DpiScaleX, bounds.Height / dpi.DpiScaleY);
    }
    private void Fit(bool settle = false)
    {
        if (_disposed || _windowState.Minimized) return;
        if (_handle != 0)
        {
            var screenHeight = PanelView.ScreenHeight(WorkArea().Height);
            if (Math.Abs(_view.ScreenMaximumHeight - screenHeight) > .1) { _view.ScreenMaximumHeight = screenHeight; RenderPanel(); Fit(settle); return; }
        }
        _view.Measure(new Size(_view.Width, double.PositiveInfinity));
        var next = _view.DesiredSize.Height + PanelView.ShellPadding.Top + PanelView.ShellPadding.Bottom;
        if (Math.Abs(Height - next) > .1 || double.IsNaN(Height)) Height = next;
        if (_handle != 0) Place(settle);
    }
    // The window goes where the user's anchor says; an expanded panel only borrows space and gives it back on collapse.
    private void Place(bool settle)
    {
        if (!_anchor.IsSet) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (settle) _anchor.Observe(NonActivatingWindow.Bounds(_handle));
        var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(_anchor.Left, _anchor.Top)).WorkingArea;
        var (left, top) = _anchor.Resolve((int)Math.Ceiling(Width * dpi.DpiScaleX), (int)Math.Ceiling(Height * dpi.DpiScaleY), new(area.Left, area.Top, area.Width, area.Height), settle);
        var current = NonActivatingWindow.Bounds(_handle);
        if (current.Left != left || current.Top != top) { _fitting = true; try { Left = left / dpi.DpiScaleX; Top = top / dpi.DpiScaleY; } finally { _fitting = false; } }
        _anchor.Applied(NonActivatingWindow.Bounds(_handle));
    }
    private void BlankDrag(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null) { if (current is ButtonBase || current is FrameworkElement { Cursor: not null }) return; current = VisualTreeHelper.GetParent(current); }
        e.Handled = true; NonActivatingWindow.Drag(_handle); Fit(settle: true); SavePosition();
    }
    private void OpenMenu(object sender, MouseButtonEventArgs e) { e.Handled = true; ShowMenu?.Invoke(); }
    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (NonActivatingWindow.TryHandleMessage(message, ref handled, out var result)) return result;
        // The taskbar button: the one place where its clicks are read (see TaskbarMessages). Only an activation needs the system asked who caused it;
        // an opening by the keyboard reports no source, so it is never taken for a click.
        var source = message == TaskbarMessages.WmActivate && Environment.TickCount64 - _keyboardOpening >= KeyboardGraceMs ? TaskbarSource.UnderCursor() : "";
        switch (TaskbarMessages.Decide(message, wParam, _windowState.Presented, _windowState.Minimized, source, Environment.TickCount64 - _shownAt))
        {
            case TaskbarCommand.Collapse: { handled = true; var back = ReturnTarget(); _windowState.Minimize(SavePosition); TaskbarSource.ReturnForeground(back); return 0; }
            case TaskbarCommand.Restore: handled = true; ShowPanel(); return 0;
            case TaskbarCommand.ReturnFocus: handled = true; TaskbarSource.ReturnForeground(ReturnTarget()); return 0;
        }
        // A screen or scale change moves the window by itself; that is not the user's move. The anchor is placed again afterwards.
        if (message == TaskbarMessages.WmActivate && (wParam.ToInt64() & 0xffff) != 0)
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed && WindowsForeground.GetForegroundWindow() == _handle)
                    TaskbarSource.ReturnForeground(ReturnTarget());
            });
        if (message is 0x007E or 0x02E0) { _reflowing = true; _ = Dispatcher.BeginInvoke(() => { try { _anchor.Recover(PositionStore.Monitors()); Fit(); } finally { _reflowing = false; } }); }
        if (message == 0x0232) { Fit(settle: true); SavePosition(); } return 0;
    }
    private void SavePosition()
    {
        if (_handle == 0 || _windowState.Minimized) return;
        var bounds = NonActivatingWindow.Bounds(_handle);
        if (bounds.IsIconic || !_anchor.IsSet) return;
        bounds = _anchor.ForSave(bounds);
        if (PositionStore.Save(bounds, _savedPosition)) _savedPosition = bounds;
        else ShowSaveNotice();
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true; Loc.Changed -= LanguageChanged; _appTimer.Stop(); _clockTimer.Stop(); Updates.Dispose(); SavePosition(); _lifetime.Cancel(); _projectPolling?.Cancel(); _statusLifetime?.Cancel();
        _view.CloseApproval(); _view.CloseNewChatMenu(); _runner.BecameIdle -= RunnerIdle; _tracker?.Dispose(); _source?.RemoveHook(WindowMessage); _monitor?.Close(); _launcher?.Close(); _guide?.CloseFromHost();
        // The quota child is stopped first (up to 2 s); then work and conversation services are closed so their caches are written.
        AppShutdown.Run(_quotaRefresh, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5),
            () => StopWorkAsync(_workTransition, _work), () => _conversations.DisposeAsync().AsTask());
        _lifetime.Dispose();
    }
}
