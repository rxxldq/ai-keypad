using System.Collections.Immutable;

namespace AiKeypad;

public sealed record ConversationSnapshot(ImmutableArray<Conversation> Visible, ImmutableArray<Conversation> Recent, ImmutableArray<TargetApp> Unavailable)
{
    internal ImmutableArray<TargetApp> MissingSources { get; init; } = [];
    internal ImmutableArray<TargetApp> FailedReads { get; init; } = [];
    internal ImmutableDictionary<TargetApp, (int Pending, int Waiting)> AskCounts { get; init; } =
        ImmutableDictionary<TargetApp, (int, int)>.Empty;
}

// No dispatcher/WPF dependency. Computation and change events are on background threads.
public sealed class ConversationService : IAsyncDisposable
{
    private readonly IConversationSource[] _sources;
    private readonly Dictionary<string, DateTimeOffset> _opened = [];
    private readonly SemaphoreSlim _gate = new(1);
    private readonly TimeSpan _interval;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _lifecycle = new();
    private readonly List<Task> _runs = [];
    private CancellationTokenSource? _polling;
    private Task _run = Task.CompletedTask;
    private bool _disposed;
    private ConversationSnapshot _snapshot = new([], [], []);
    public ConversationService(IEnumerable<IConversationSource> sources, TimeSpan? interval = null, Func<DateTimeOffset>? clock = null)
    { _sources = sources.ToArray(); _interval = interval ?? TimeSpan.FromSeconds(2); _clock = clock ?? (() => DateTimeOffset.UtcNow); }
    public static ConversationService CreateDefault() => CreateDefault(null);
    internal static ConversationService CreateDefault(Func<TargetApp, bool>? includesApp)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var projects = Path.Combine(home, ".claude", "projects");
        return new([new ClaudeConversationSource(Path.Combine(roaming, "Claude", "claude-code-sessions"), Path.Combine(home, ".claude", "sessions"), transcriptProjects: projects),
            new CodexConversationSource(Path.Combine(home, ".codex", "state_5.sqlite")),
            new NimbalystConversationSource(Path.Combine(roaming, "@nimbalyst", "electron", "sqlite-db", "nimbalyst.sqlite"), projects)])
            { IncludesApp = includesApp, AppRunning = DesktopActions.AppRunning };
    }
    internal ReadMetrics? Metrics { get; set; }
    internal Func<TargetApp, bool>? IncludesApp { get; init; }
    internal Func<TargetApp, bool?>? AppRunning { get; init; }
    public ConversationSnapshot Current => Volatile.Read(ref _snapshot);
    // False until the first complete read; an empty snapshot before that means "not read yet", not "no chats".
    public bool HasRead => Volatile.Read(ref _hasRead);
    private bool _hasRead;
    public event Action<ConversationSnapshot>? Changed;
    public event Action<string>? Notice;
    public void SetPresentation(bool visible, bool conversationsExpanded)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var active = visible && conversationsExpanded;
            if (active == (_polling is not null)) return;
            if (!active) { _polling!.Cancel(); _polling = null; return; }
            var cancel = new CancellationTokenSource(); _polling = cancel;
            var previous = _run;
            _run = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    while (!cancel.IsCancellationRequested)
                    {
                        await BackgroundPoll.Run(() => RefreshCore(cancel.Token), cancel.Token).ConfigureAwait(false);
                        await Task.Delay(_interval, cancel.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                finally { cancel.Dispose(); }
            });
            _runs.Add(_run);
        }
    }
    // Explicit one-shot for a launcher/catalog caller; does not start polling.
    public Task<ConversationSnapshot> ReadOnceAsync(CancellationToken cancellationToken = default) => Task.Run(() => RefreshCore(cancellationToken), cancellationToken);
    public void MarkOpened(Conversation conversation)
    { lock (_opened) _opened[conversation.Key] = _clock(); }
    private async Task<ConversationSnapshot> RefreshCore(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            var all = new List<Conversation>(); var unavailable = new List<TargetApp>();
            var missing = new List<TargetApp>(); var failed = new List<TargetApp>();
            foreach (var source in _sources)
            {
                token.ThrowIfCancellationRequested();
                if (IncludesApp?.Invoke(source.App) == false) continue;
                using var timing = Metrics?.Track("conversation." + source.App);
                try
                {
                    var read = source.Read();
                    all.AddRange(read.Items);
                    if (read.Unavailable) unavailable.Add(source.App);
                    if (read.MissingSource) missing.Add(source.App);
                    if (read.ReadFailed) failed.Add(source.App);
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    all.AddRange(Current.Recent.Where(c => c.App == source.App));
                    unavailable.Add(source.App);
                }
            }
            token.ThrowIfCancellationRequested();
            if (IncludesApp is { } includes)
            {
                all.RemoveAll(c => !includes(c.App));
                unavailable.RemoveAll(app => !includes(app));
                missing.RemoveAll(app => !includes(app));
                failed.RemoveAll(app => !includes(app));
            }
            ImmutableArray<Conversation> visible, recent;
            ImmutableDictionary<TargetApp, (int Pending, int Waiting)> counts;
            var closed = all.Where(c => c.RawAsk is not null).Select(c => c.App).Distinct()
                .Where(app => AppRunning?.Invoke(app) == false).ToHashSet();
            lock (_opened)
            {
                var now = _clock();
                var resolved = all.Select(c => ConversationRules.Resolve(c, _opened, now) with
                    { AppClosed = c.RawAsk is not null && closed.Contains(c.App) }).ToArray();
                visible = ConversationRules.SelectResolved(resolved);
                counts = resolved.DistinctBy(c => c.Key).GroupBy(c => c.App).ToImmutableDictionary(g => g.Key,
                    g => (g.Count(c => c.Ask is not null), g.Count(c => c.IsWaitingForApprovalCheck)));
                recent = resolved.GroupBy(c => c.App).SelectMany(g => g.OrderByDescending(c => c.Activity).Take(60)).ToImmutableArray();
            }
            var next = new ConversationSnapshot(visible, recent, unavailable.ToImmutableArray())
                { MissingSources = missing.ToImmutableArray(), FailedReads = failed.ToImmutableArray(), AskCounts = counts };
            var old = Current;
            var first = !HasRead;
            Volatile.Write(ref _hasRead, true);
            if (first || !old.Visible.SequenceEqual(next.Visible) || !old.Recent.SequenceEqual(next.Recent) ||
                !old.Unavailable.SequenceEqual(next.Unavailable) || !old.MissingSources.SequenceEqual(next.MissingSources) ||
                !old.FailedReads.SequenceEqual(next.FailedReads) || old.AskCounts.Count != counts.Count ||
                counts.Any(pair => !old.AskCounts.TryGetValue(pair.Key, out var previous) || previous != pair.Value))
            {
                Volatile.Write(ref _snapshot, next); Changed?.Invoke(next);
                var newlyUnavailable = next.Unavailable.Except(old.Unavailable.Except(old.MissingSources)).Except(next.MissingSources).ToArray();
                if (newlyUnavailable.Length > 0) Notice?.Invoke(Loc.Format("conv.unavailable", string.Join(Loc.Get("list.separator"), newlyUnavailable)));
            }
            return Current;
        }
        finally { _gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        Task[] runs;
        lock (_lifecycle) { if (_disposed) return; _disposed = true; _polling?.Cancel(); _polling = null; runs = _runs.ToArray(); }
        await Task.WhenAll(runs).ConfigureAwait(false);
    }
}

public sealed class QuotaRefreshService(QuotaService quota, TimeSpan? interval = null) : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _visible;
    private Task _run = Task.CompletedTask;
    private Task? _startup;
    private Task? _manual;
    private DateTimeOffset _lastScheduled;
    private bool _disposed;
    public Task StartAsync()
    { lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); return _startup ??= BackgroundPoll.Run(() => quota.RefreshAsync(_lifetime.Token), _lifetime.Token); } }
    internal Task RefreshNowAsync()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_manual is null || _manual.IsCompleted) _manual = quota.RefreshAsync(_lifetime.Token);
            return _manual;
        }
    }
    public void SetVisible(bool visible)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (visible == (_visible is not null)) return;
            if (!visible) { _visible!.Cancel(); _visible = null; return; }
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); _visible = cancel;
            var previous = _run;
            _run = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    var refreshEvery = interval ?? TimeSpan.FromMinutes(10);
                    var readEvery = refreshEvery < TimeSpan.FromMinutes(1) ? refreshEvery : TimeSpan.FromMinutes(1);
                    while (!cancel.IsCancellationRequested)
                    {
                        if (DateTimeOffset.UtcNow - _lastScheduled >= refreshEvery)
                        { await BackgroundPoll.Run(() => quota.RefreshAsync(cancel.Token), cancel.Token).ConfigureAwait(false); _lastScheduled = DateTimeOffset.UtcNow; }
                        else await BackgroundPoll.Run(() => quota.ReadAsync(cancel.Token), cancel.Token).ConfigureAwait(false);
                        await Task.Delay(readEvery, cancel.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                finally { cancel.Dispose(); }
            });
        }
    }
    public async ValueTask DisposeAsync()
    {
        Task[] runs;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel(); _visible?.Cancel(); _visible = null;
            runs = [_run, _startup ?? Task.CompletedTask, _manual ?? Task.CompletedTask];
        }
        try { await Task.WhenAll(runs).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        finally { _lifetime.Dispose(); }
    }
}

internal static class BackgroundPoll
{
    internal static async Task Run(Func<Task> refresh, CancellationToken token)
    {
        try { await refresh().ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning("AiKeypad background refresh failed; polling will continue.");
        }
    }
}
