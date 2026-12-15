namespace AiKeypad;

// Pure wording for elapsed time. Day boundaries are local calendar days, never UTC dates.
internal static class WorkText
{
    internal static string Duration(TimeSpan span)
    {
        var minutes = Math.Max(0, (int)span.TotalMinutes);
        return minutes < 60 ? Loc.Plural("time.minutes", minutes) : Loc.Format(minutes / 60 == 1 && !Loc.IsChinese ? "time.hoursMinutes.one" : "time.hoursMinutes.other", minutes / 60, minutes % 60);
    }

    // A run that began within the last day reads as a length; an older one reads as when it began.
    internal static string Elapsed(DateTimeOffset start, DateTimeOffset now)
    {
        var age = now - start;
        if (age < TimeSpan.FromDays(1)) return Duration(age);
        var days = Math.Max(1, (now.ToLocalTime().Date - start.ToLocalTime().Date).Days);
        return days == 1 ? Loc.Format("time.startedYesterday", start.ToLocalTime().ToString("HH:mm")) : Loc.Plural("time.startedDaysAgo", days);
    }

    internal static string Started(DateTimeOffset start, DateTimeOffset now) =>
        now - start < TimeSpan.FromDays(1) ? Loc.Format("time.startedDuration", start.ToLocalTime().ToString("HH:mm"), Duration(now - start)) : Elapsed(start, now);

    internal static string Took(DateTimeOffset start, DateTimeOffset end) => Loc.Format("time.took", Duration(end - start));
}
