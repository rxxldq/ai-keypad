using System.Drawing;
using System.Windows.Forms;

namespace AiKeypad;

internal sealed class MicroTrayIcon : IDisposable
{
    private readonly MainWindow _panel;
    private readonly MicroStartupRegistration _startup = new();
    private readonly NotifyIcon _icon;
    private readonly MicroTrayMenu _menu = new();
    private readonly ToolStripMenuItem _toggle;
    private readonly ToolStripMenuItem _startupItem;
    private readonly Icon _image;
    private readonly ToolStripMenuItem _askItem;
    private readonly ToolStripMenuItem _monitorItem, _divisionItem, _divisionGuide, _divisionMenu = new(), _startMenu = new(), _whereItem = new(), _desktopItem, _taskbarItem;
    private readonly Dictionary<DivisionStartMode, ToolStripMenuItem> _startItems = [];
    private readonly ToolStripMenuItem _appsItem = new(), _languageItem = new(), _colorsItem = new(), _launcherItem = new(), _exitItem = new(), _guideItem = new(), _aboutItem = new();
    private readonly ToolStripMenuItem _langSystem, _langZh, _langEn;
    private readonly ToolStripMenuItem _claudeQuota, _claudeRepair;
    public MicroTrayIcon(MainWindow panel, Action exit)
    {
        _panel = panel;
        _toggle = new ToolStripMenuItem("", null, (_, _) => panel.TogglePanel());
        _startupItem = new ToolStripMenuItem("", null, (_, _) => ToggleStartup());
        _askItem = new ToolStripMenuItem("", null, (_, _) => { panel.SaveSettings(panel.Settings with { AskOnStartup = !panel.Settings.AskOnStartup }); Refresh(); });
        var colors = _colorsItem;
        foreach (var theme in Theme.Palettes) colors.DropDownItems.Add(new ToolStripMenuItem("", null, (_, _) => panel.SetTheme(theme.Id)) { Tag = theme.Id });
        _langSystem = new("", null, (_, _) => panel.SetLanguage(UiLanguage.System)); _langZh = new("", null, (_, _) => panel.SetLanguage(UiLanguage.Chinese)); _langEn = new("", null, (_, _) => panel.SetLanguage(UiLanguage.English));
        _languageItem.DropDownItems.AddRange([_langSystem, _langZh, _langEn]);
        _launcherItem.Click += (_, _) => panel.ShowLauncher(); _exitItem.Click += (_, _) => exit();
        _guideItem.Click += (_, _) => panel.ShowGuide(); _aboutItem.Click += (_, _) => panel.ShowAbout();
        _monitorItem = new("", null, (_, _) => _panel.ShowWork());
        _divisionItem = new("", null, (_, _) => ChangeRoles(_panel.ToggleDivision));
        _divisionGuide = new("", null, (_, _) => panel.ShowGuide(false, GuidePage.Division));
        _desktopItem = new("", null, (_, _) => panel.SetDesktopIcon(panel.DesktopIcon() != DesktopIconState.On));
        _taskbarItem = new("", null, (_, _) => panel.SetTaskbarIcon(!panel.Settings.TaskbarIcon));
        // Three entries collapse into one submenu each, so the main menu has fewer items than before.
        _whereItem.DropDownItems.AddRange([_startupItem, _desktopItem, _taskbarItem]);
        // The desktop is read only when this submenu is opened, not whenever the main menu opens.
        _whereItem.DropDownOpening += (_, _) => _desktopItem.Checked = panel.DesktopIcon() == DesktopIconState.On;
        foreach (var mode in Enum.GetValues<DivisionStartMode>()) { var item = new ToolStripMenuItem("", null, (_, _) => ChangeRoles(() => panel.SetDivisionStart(mode))); _startItems[mode] = item; _startMenu.DropDownItems.Add(item); }
        _divisionMenu.DropDownItems.AddRange([_divisionItem, _startMenu, _divisionGuide]);
        _claudeQuota = new("", null, (_, _) => panel.ConfigureClaudeStatusline());
        _claudeRepair = new("", null, (_, _) => panel.ConfigureClaudeStatusline(repair: true));
        _menu.Items.AddRange([_toggle, _monitorItem, _launcherItem, colors,
            _whereItem, _askItem, _divisionMenu, _claudeQuota, _claudeRepair, _appsItem, _languageItem, _guideItem, _aboutItem,
            new ToolStripSeparator(), _exitItem]);
        _menu.Items.Insert(4, new ToolStripControlHost(new ThemeSwatches(panel.SetTheme)) { AutoSize = false, Width = 178, Height = 46 });
        _menu.Opening += (_, _) => Refresh();
        _menu.ShowPanelWithKeyboard = () =>
        {
            if (!_toggle.Selected || panel.IsPresented) return false;
            _menu.Close();
            _ = panel.Dispatcher.BeginInvoke(panel.ShowPanelWithKeyboard);
            return true;
        };
        _image = LoadApplicationIcon();
        _icon = new NotifyIcon { Icon = _image, Text = Loc.Get("app.name"), ContextMenuStrip = _menu, Visible = true };
        _icon.DoubleClick += (_, _) => panel.TogglePanel();
        ApplyText(); Loc.Changed += LanguageChanged;
    }
    private void ChangeRoles(Action change) => ChangeRoles(_panel.RolesBusy, change,
        message => _icon.ShowBalloonTip(4000, Loc.Get("app.name"), message, ToolTipIcon.Info));

    internal static void ChangeRoles(bool installing, Action change, Action<string> notify)
    {
        if (installing) notify(Loc.Get("roles.stillInstalling"));
        else change();
    }

    private void LanguageChanged() { if (!_panel.Dispatcher.HasShutdownStarted) _ = _panel.Dispatcher.BeginInvoke(ApplyText); }
    // Menu texts follow the language at once; the language names themselves are always written in their own language.
    private void ApplyText()
    {
        _startupItem.Text = Loc.Get("tray.startup"); _askItem.Text = Loc.Get("tray.askAtStartup"); _colorsItem.Text = Loc.Get("tray.colors");
        foreach (ToolStripItem item in _colorsItem.DropDownItems) if (item.Tag is string id) item.Text = Loc.Get("theme." + id);
        _monitorItem.Text = Loc.Get(_panel.IsProgress ? "work.progress.title" : "round.work"); _guideItem.Text = Loc.Get("guide.btn.tutorial"); _aboutItem.Text = Loc.Get("tray.about"); _divisionMenu.Text = Loc.Get("tray.division"); _divisionItem.Text = Loc.Get("tray.divisionOn"); _divisionGuide.Text = Loc.Get("tray.divisionGuide");
        _whereItem.Text = Loc.Get("tray.where"); _desktopItem.Text = Loc.Get("tray.desktopIcon"); _taskbarItem.Text = Loc.Get("tray.taskbarIcon"); _startMenu.Text = Loc.Get("tray.divisionStart");
        foreach (var (mode, item) in _startItems) item.Text = Loc.Get("guide.start." + DivisionStarts.Name(mode));
        _claudeQuota.Text = Loc.Get(_claudeQuota.Checked ? "claude.restore" : "claude.title");
        _claudeRepair.Text = Loc.Get("claude.repair"); _appsItem.Text = Loc.Get("tray.apps"); _launcherItem.Text = Loc.Get("launcher.title"); _exitItem.Text = Loc.Get("tray.exit");
        _languageItem.Text = Loc.Get("tray.language"); _langSystem.Text = Loc.Get("tray.lang.system"); _langZh.Text = Loc.Get("tray.lang.zh"); _langEn.Text = Loc.Get("tray.lang.en");
        _langSystem.Checked = Loc.Choice == UiLanguage.System; _langZh.Checked = Loc.Choice == UiLanguage.Chinese; _langEn.Checked = Loc.Choice == UiLanguage.English;
        _toggle.Text = Loc.Get(_panel.IsPresented ? "tray.hide" : "tray.show"); _icon.Text = Loc.Get("app.name");
    }
    private static Icon LoadApplicationIcon()
    {
        if (Environment.ProcessPath is string executable)
        {
            using var extracted = Icon.ExtractAssociatedIcon(executable);
            if (extracted is not null) return (Icon)extracted.Clone();
        }
        return (Icon)SystemIcons.Application.Clone();
    }
    private void Refresh()
    {
        var claude = _panel.ClaudeQuotaMenu();
        _claudeQuota.Visible = claude.Visible;
        _claudeQuota.Checked = claude.Installed;
        _claudeQuota.ToolTipText = claude.RecoveryMissing ? Loc.Get("claude.recoveryMissing") : "";
        _claudeRepair.Visible = claude.Repair;
        ApplyText();
        _askItem.Checked = _panel.Settings.AskOnStartup;
        _divisionItem.Checked = _monitorItem.Visible = _startMenu.Visible = _panel.Settings.Division;
        foreach (var (mode, item) in _startItems) item.Checked = _panel.Settings.DivisionStart == mode;
        _taskbarItem.Checked = _panel.Settings.TaskbarIcon;
        var previousApps = _appsItem.DropDownItems.Cast<ToolStripItem>().ToArray();
        _appsItem.DropDownItems.Clear();
        foreach (var item in previousApps) item.Dispose();
        foreach (var app in _panel.Apps.Installed)
        {
            var item = new ToolStripMenuItem(app.DisplayName, null, (_, _) => _panel.ToggleApplication(app))
            { Checked = _panel.Apps.Find(app.Id) is not null };
            _appsItem.DropDownItems.Add(item);
        }
        _appsItem.DropDownItems.Add(new ToolStripMenuItem(Loc.Get("tray.addCurrent"), null, (_, _) => _panel.AddCurrentApplication()));
        try
        {
            var startup = _startup.State();
            _startupItem.Checked = startup == StartupRegistrationState.Current;
            _startupItem.ToolTipText = startup == StartupRegistrationState.Elsewhere ? Loc.Get("tray.startupElsewhere") : "";
            _startupItem.Enabled = true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { _startupItem.Enabled = false; _panel.SetStatus(Loc.Get("tray.startupReadFailed")); }
    }
    private void ToggleStartup()
    {
        try { _panel.SetStartup(_startup.State() != StartupRegistrationState.Current); Refresh(); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException or InvalidOperationException)
        { _panel.SetStatus(Loc.Get("tray.startupUpdateFailed")); }
    }
    public void ShowAtCursor()
    {
        var previous = WindowsForeground.GetForegroundWindow();
        void Restore(object? sender, ToolStripDropDownClosedEventArgs args)
        {
            _menu.Closed -= Restore;
            if (args.CloseReason == ToolStripDropDownCloseReason.ItemClicked) return;
            _ = _panel.Dispatcher.BeginInvoke(() =>
            {
                if (WindowsForeground.IsOwnWindow(WindowsForeground.GetForegroundWindow()))
                    TaskbarSource.ReturnForeground(previous);
            });
        }
        _menu.Closed += Restore;
        _menu.Show(Cursor.Position);
        if (!_menu.Visible) _menu.Closed -= Restore;
    }
    public void Dispose()
    {
        Loc.Changed -= LanguageChanged;
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _image.Dispose();
    }
}

internal sealed class ThemeSwatches(Action<string> select) : Control
{
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e); e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        for (var i = 0; i < Theme.Palettes.Length; i++)
        {
            var theme = Theme.Palettes[i]; var color = ColorTranslator.FromHtml(theme.Id == "graphite" ? theme.GlassTop : theme.AccentTop);
            using var fill = new SolidBrush(color); using var ring = new Pen(theme.Id == Theme.Current.Id ? color : Color.LightGray, theme.Id == Theme.Current.Id ? 2 : 1);
            var rect = new Rectangle(i * 42 + 4, 5, 34, 34); e.Graphics.DrawEllipse(ring, rect); rect.Inflate(-5, -5); e.Graphics.FillEllipse(fill, rect);
        }
    }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e); var index = e.X / 42; if (index < 0 || index >= Theme.Palettes.Length) return;
        select(Theme.Palettes[index].Id); Invalidate();
    }
}
