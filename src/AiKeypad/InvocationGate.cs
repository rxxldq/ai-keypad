namespace AiKeypad;

internal sealed class InvocationGate
{
    internal const string QueryTimeout = "query_timeout";
    internal const string IssuedTimeout = "issued_timeout";
    private const int Pending = 0, Issued = 1, Expired = 2;
    private int _state;

    // The native call is outside any lock: a blocked provider cannot delay the timeout response.
    // The compare/exchange is the single arbitration point shared by UIA and the first key-down.
    public bool TryInvoke(Func<bool> stillValid, Action invoke)
    {
        if (Volatile.Read(ref _state) != Pending || !stillValid()) return false;
        if (Interlocked.CompareExchange(ref _state, Issued, Pending) != Pending) return false;
        invoke();
        return true;
    }
    public string Expire() => Interlocked.CompareExchange(ref _state, Expired, Pending) == Issued
        ? IssuedTimeout : QueryTimeout;
}
