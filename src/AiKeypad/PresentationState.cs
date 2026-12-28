using System.Collections.Immutable;

namespace AiKeypad;

internal sealed class WorkMode(bool saved)
{
    internal bool Saved { get; private set; } = saved;
    internal bool Detail { get; private set; } = saved;
    internal void Open(bool forceDetail) => Detail = forceDetail || Saved;
    internal void Select(bool detail) => Saved = Detail = detail;
}

// Several services report within one dispatcher turn at startup; one render serves them all.
internal sealed class RenderQueue(System.Windows.Threading.Dispatcher dispatcher, Action render)
{
    private int _queued;
    internal void Request()
    {
        if (Interlocked.Exchange(ref _queued, 1) == 1) return;
        _ = dispatcher.BeginInvoke(() => { Volatile.Write(ref _queued, 0); render(); }, System.Windows.Threading.DispatcherPriority.Render);
    }
}

internal sealed class PanelPresentation
{
    internal string? Expanded { get; private set; }
    internal string? ExpandedProject { get; private set; }
    internal bool Projects { get; private set; }
    internal bool Collapsed { get; set; }
    // In the project list the open project stays open behind the chat, so closing the chat leads back to it.
    internal void Toggle(string key) { Expanded = Expanded == key ? null : key; if (!Projects) ExpandedProject = null; }
    internal void ToggleProject(string key) { ExpandedProject = ExpandedProject == key ? null : key; Expanded = null; }
    internal static IEnumerable<T> Visible<T>(IEnumerable<T> items, Func<T, string> key, string? selected, int maximum)
    {
        var all = items.ToArray(); var result = all.Take(maximum).ToArray();
        var selectedItem = all.FirstOrDefault(i => key(i) == selected);
        if (selectedItem is not null && !result.Any(i => key(i) == selected)) return all.Where(i => key(i) == selected || result.Take(maximum - 1).Any(r => key(r) == key(i)));
        return result;
    }
    internal void ToggleProjects() { Projects = !Projects; Collapsed = false; Expanded = null; }
    internal static bool SupportsApproval(TargetApp app) => app == TargetApp.Claude || app == TargetApp.Codex;
    internal static bool CanApprove(Conversation c, Target foreground) =>
        SupportsApproval(c.App) && foreground.IsValid && foreground.App == c.App;
    internal static IEnumerable<Conversation> ProjectConversations(ProjectEntry p, IEnumerable<Conversation> conversations) => conversations
        .Where(c => c.App == p.App && c.ProjectId is { Length: > 0 } id && (id == p.Id || (p.Path is not null && ProjectCatalog.NormalizePath(id) is { } path && path.Equals(ProjectCatalog.NormalizePath(p.Path), StringComparison.OrdinalIgnoreCase))))
        .OrderByDescending(c => c.Activity).Take(2);
    internal static string Relative(DateTimeOffset time, DateTimeOffset now)
    {
        if (time == DateTimeOffset.MinValue || time > now) return "";
        var age = now - time;
        if (age.TotalMinutes < 1) return Loc.Get("time.justNow");
        if (age.TotalHours < 1) return Loc.Plural("time.minutesAgo", (int)age.TotalMinutes);
        // Compare calendar days in one zone: a UTC timestamp and a local clock disagree about the date for hours each day.
        var days = (now.ToLocalTime().Date - time.ToLocalTime().Date).Days;
        return days <= 0 ? Loc.Plural("time.hoursAgo", (int)age.TotalHours) : days == 1 ? Loc.Get("time.yesterday") : age.TotalDays < 7 ? Loc.Plural("time.daysAgo", days) : age.TotalDays < 14 ? Loc.Get("time.lastWeek") : time.ToLocalTime().ToString(Loc.Get("time.dateFormat"), Loc.Culture);
    }
}
internal sealed class SharedWork : IAsyncDisposable
{
    internal WorkMonitorService Service { get; }
    internal WorkMonitorSnapshot Snapshot { get; private set; } = new([], [], [], DateTimeOffset.MinValue);
    internal ImmutableArray<WorkGroup> Groups { get; private set; } = [];
    // Division leaves out chats that ended a while ago; the panel still lists them, so it keeps their steps.
    private ImmutableArray<WorkGroup> _older = [];
    internal event Action? Changed;
    private bool _panel, _panelExpanded, _monitor;
    private long _minute;
    internal SharedWork(WorkMonitorService service) { Service = service; service.Changed += Updated; }
    private void Updated(WorkMonitorSnapshot snapshot)
    {
        Snapshot = snapshot;
        var groups = snapshot.Details ? WorkDivision.Build(snapshot, snapshot.Time) : WorkDivision.Progress(snapshot);
        var older = snapshot.Details ? WorkDivision.Progress(snapshot).Where(p => !groups.Any(g => g.Key == p.Key)).ToImmutableArray() : [];
        var minute = snapshot.Details ? snapshot.Time.ToUnixTimeSeconds() / 60 : 0;
        if (Same(Groups, groups) && Same(_older, older) && _minute == minute) return;
        _minute = minute; Groups = groups; _older = older; Changed?.Invoke();
    }
    private static bool Same(ImmutableArray<WorkGroup> left, ImmutableArray<WorkGroup> right) =>
        left.Length == right.Length && left.Zip(right).All(pair =>
            pair.First with { Assignments = [], PlanSteps = [] } == pair.Second with { Assignments = [], PlanSteps = [] } &&
            pair.First.Assignments.SequenceEqual(pair.Second.Assignments) && pair.First.PlanSteps.SequenceEqual(pair.Second.PlanSteps));
    internal void SetPanel(bool visible, bool expanded = false) { _panel = visible; _panelExpanded = expanded; UpdateMode(); }
    internal void SetMonitor(bool visible) { _monitor = visible; UpdateMode(); }
    private void UpdateMode()
    {
        Service.SetDetails(_monitor || _panel && _panelExpanded);
        Service.SetVisible(_panel || _monitor);
    }
    internal ImmutableArray<WorkGroup> ForPanel(IEnumerable<Conversation> conversations) => WorkDivision.Rename(Groups.AddRange(_older), conversations);
    internal ImmutableArray<WorkGroup> Named(IEnumerable<Conversation> conversations) => WorkDivision.Rename(Groups, conversations);
    public async ValueTask DisposeAsync() { Service.Changed -= Updated; await Service.DisposeAsync(); }
}
internal static class WindowPlacement
{
    internal static double ExpandedTop(double top, double oldHeight, double height, double bottom, double workTop) => Math.Max(workTop, Math.Min(top, bottom - height));
    internal static (double Left, double Top) Beside(double panelLeft, double panelTop, double panelWidth, double width, double height, System.Windows.Rect work)
    {
        var left = panelLeft - width - 30;
        if (left < work.Left) left = panelLeft + panelWidth + 30;
        if (left + width > work.Right) left = work.Left + (work.Width - width) / 2;
        return (Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - width)), Math.Clamp(panelTop, work.Top, Math.Max(work.Top, work.Bottom - height)));
    }
}
