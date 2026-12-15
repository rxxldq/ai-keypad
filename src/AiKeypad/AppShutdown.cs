namespace AiKeypad;

// Exit order: the quota child process is cancelled first (waiting at most `quotaWait`), only then are the other services closed.
internal static class AppShutdown
{
    internal static void Run(QuotaRefreshService quota, TimeSpan quotaWait, TimeSpan restWait, params Func<Task>[] rest)
    {
        Bounded(() => quota.DisposeAsync().AsTask(), quotaWait);
        Bounded(() => Task.WhenAll(rest.Select(close => close())), restWait);
    }
    // Off the caller's synchronization context, so a closing window cannot deadlock itself.
    private static void Bounded(Func<Task> work, TimeSpan limit)
    {
        try { _ = Task.Run(work).Wait(limit); }
        catch (AggregateException) { }
    }
}
