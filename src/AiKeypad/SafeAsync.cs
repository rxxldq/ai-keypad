namespace AiKeypad;

// The one place a fire-and-forget UI action is started. A failure shows a short status and logs only the exception type
// (never its message, which may carry a path or a title); it never leaves the handler and so never ends the program.
internal static class Safe
{
    internal static string Failed => Loc.Get("safe.failed");
    // For DispatcherUnhandledException: report the type only, show the status, and keep the program running.
    internal static bool Unhandled(Exception e, Action<string>? status)
    {
        System.Diagnostics.Trace.TraceWarning("AiKeypad unhandled exception: " + e.GetType().Name);
        try { status?.Invoke(Failed); } catch (Exception) { }
        return true;
    }
    internal static void Fire(Func<Task> work, Action<string>? status = null) => _ = Observe(work, status);
    internal static async Task Observe(Func<Task> work, Action<string>? status)
    {
        try { await work(); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceWarning("AiKeypad action failed: " + e.GetType().Name);
            try { status?.Invoke(Failed); } catch (Exception) { }
        }
    }
}
