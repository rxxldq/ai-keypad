namespace AiKeypad;

internal sealed class SingleInstance : IDisposable
{
    internal const string MutexName = @"Local\AiKeypad.Panel";
    internal const string EventName = @"Local\AiKeypad.Panel.Show";
    internal const string StartupEventName = @"Local\AiKeypad.Panel.Startup";
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show, _startup;
    private RegisteredWaitHandle? _showWait, _startupWait;
    public bool IsFirst { get; }
    // `scope` only separates the names for tests. A second launch from the login entry (--startup) signals "startup",
    // which the running instance judges by the full-screen state and the setting; any other launch signals "show".
    public SingleInstance(string? scope = null, bool startup = false)
    {
        var suffix = scope is null ? "" : "." + scope;
        // Create the events before claiming the mutex: a racing second launch can signal safely.
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, EventName + suffix);
        _startup = new EventWaitHandle(false, EventResetMode.AutoReset, StartupEventName + suffix);
        _mutex = new Mutex(true, MutexName + suffix, out var created);
        IsFirst = created;
        if (!IsFirst) (startup ? _startup : _show).Set();
    }
    public void Listen(Action show, Action startup)
    {
        _showWait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, false);
        _startupWait = ThreadPool.RegisterWaitForSingleObject(_startup, (_, _) => startup(), null, Timeout.Infinite, false);
    }
    public void Dispose()
    {
        _showWait?.Unregister(null); _startupWait?.Unregister(null);
        _show.Dispose(); _startup.Dispose();
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
