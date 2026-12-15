namespace AiKeypad;

// Language-independent identifiers for task, group and plan-step states. They are stored in caches and compared by logic;
// the wording the user sees comes from Label() only.
internal static class WorkStatus
{
    // Task states read from the sources.
    internal const string Running = "running", Pending = "pending", Idle = "idle", Ended = "ended", EndedMetadata = "ended_metadata",
        Error = "error", Aborted = "aborted", Unknown = "unknown", UnknownGap = "unknown_gap", UnknownNoTurn = "unknown_no_turn",
        UnknownIdle = "unknown_idle", StaleRunning = "stale_running", EndedAgent = "ended_agent", ErrorAgent = "error_agent",
        AbortedAgent = "aborted_agent", UnverifiedAgent = "unverified_agent", UnverifiedCall = "unverified_call", Awaiting = "awaiting";
    // Group and assignment states shown in the panel and the tasks window.
    internal const string Active = "active", Waiting = "waiting", Done = "done", Failed = "failed", Unconfirmed = "unconfirmed";
    // Plan step states.
    internal const string Doing = "doing", Todo = "todo";
    // Placeholder for "no value" in model, effort and project fields read from sources.
    internal const string UnknownValue = "unknown";
    internal const string RouteApp = "route";

    internal static bool IsEnded(string status) => status is Ended or EndedMetadata or EndedAgent;
    internal static bool IsError(string status) => status is Error or ErrorAgent;
    internal static bool IsAborted(string status) => status is Aborted or AbortedAgent;
    internal static bool IsFinished(string status) => IsEnded(status) || IsError(status) || IsAborted(status);
    internal static bool IsPendingFamily(string status) => status is Pending or UnverifiedAgent or UnverifiedCall;
    internal static bool IsLive(string status) => status is Active or Waiting;

    // Roles of an executor.
    internal const string RoleManager = "manager", RoleImplementation = "implementation", RoleReview = "review", RoleEvaluation = "evaluation",
        RoleDesign = "design", RoleResearch = "research", RoleOther = "other";

    internal static string Label(string status) => Loc.Has("state." + status) ? Loc.Get("state." + status) : status;
    internal static string RoleLabel(string role) => Loc.Has("role." + role) ? Loc.Get("role." + role) : role;
}
