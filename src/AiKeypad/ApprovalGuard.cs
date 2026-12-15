using System.Text.RegularExpressions;

namespace AiKeypad;

internal interface IWindowDocuments { IReadOnlyList<string> DocumentNames(nint window); }
internal enum IdentityResult { Match, Other, Unknown }

// The foreground window must prove it shows the conversation whose drawer was clicked. The window's document name is
// "<title> - <app suffix>"; it is compared whole, never by containment.
internal static class ConversationIdentity
{
    internal static string Squash(string? text) => Regex.Replace((text ?? "").Trim(), @"\s+", " ");

    private static string? TitleOf(TargetApp app, string documentName)
    {
        var name = Squash(documentName);
        foreach (var suffix in AppCatalog.BuiltIn(app)?.DocumentTitles ?? [])
        {
            var tail = " - " + suffix;
            if (name.Length > tail.Length && name.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) return name[..^tail.Length].Trim();
        }
        return null;
    }

    internal static IdentityResult Check(Conversation expanded, IEnumerable<string> documentNames, IEnumerable<Conversation> known)
    {
        var titles = documentNames.Select(n => TitleOf(expanded.App, n)).Where(t => !string.IsNullOrEmpty(t)).ToArray();
        var wanted = Squash(expanded.Title);
        if (wanted.Length == 0 || titles.Length == 0) return IdentityResult.Unknown;
        if (!titles.Contains(wanted, StringComparer.Ordinal)) return IdentityResult.Other;
        // A title shared by two conversations of one app proves nothing.
        var twin = known.Any(c => c.App == expanded.App && c.Id != expanded.Id && Squash(c.Title) == wanted);
        return twin ? IdentityResult.Unknown : IdentityResult.Match;
    }
}

internal sealed class ApprovalGuard(IWindowDocuments documents, Func<CancellationToken, ConversationSnapshot> fresh)
{
    internal static string OtherConversation => Loc.Get("guard.other");
    internal static string UnknownConversation => Loc.Get("guard.unknown");

    // Null means the foreground window is the expanded conversation (or provably the only one waiting).
    internal string? Check(Conversation expanded, Target target, CancellationToken cancellation, bool retryDocumentFailure = false)
    {
        if (!PanelPresentation.SupportsApproval(expanded.App)) return UnknownConversation;
        var snapshot = fresh(cancellation);
        if (snapshot.Unavailable.Contains(expanded.App)) return UnknownConversation;
        var known = snapshot.Recent.Concat(snapshot.Visible).DistinctBy(c => c.Key).ToArray();
        var current = known.FirstOrDefault(c => c.Key == expanded.Key);
        if (current is null || string.IsNullOrWhiteSpace(current.Title)) return UnknownConversation;
        cancellation.ThrowIfCancellationRequested();
        IReadOnlyList<string> names;
        try { names = documents.DocumentNames(target.Handle); }
        catch (Exception e) when (!retryDocumentFailure &&
            e is (System.Runtime.InteropServices.COMException or System.Windows.Automation.ElementNotAvailableException or InvalidOperationException)) { names = []; }
        switch (ConversationIdentity.Check(current, names, known))
        {
            case IdentityResult.Match: return null;
            case IdentityResult.Other: return OtherConversation;
        }
        if (snapshot.AskCounts.GetValueOrDefault(expanded.App).Waiting > 1) return UnknownConversation;
        var waiting = known.Where(c => c.App == expanded.App && c.IsWaitingForApprovalCheck).Take(2).ToArray();
        return waiting.Length == 1 && waiting[0].Key == expanded.Key ? null : UnknownConversation;
    }
}

internal sealed class ApprovalClicks
{
    private bool _running;
    private DateTimeOffset _quietUntil = DateTimeOffset.MinValue;
    internal bool TryBegin(DateTimeOffset now)
    {
        if (_running || now < _quietUntil) return false;
        _running = true; return true;
    }
    internal void End(DateTimeOffset now) { _running = false; _quietUntil = now + TimeSpan.FromSeconds(1); }
}
