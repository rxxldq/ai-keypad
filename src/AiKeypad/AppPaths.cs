using System.Text;

namespace AiKeypad;

internal sealed record ActionLogEntry(Guid AttemptId, TargetApp Target, KeyAction Action, string Result, long Milliseconds);

internal static class AppPaths
{
    private static readonly object LogLock = new();
    public static string Root => Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiKeypad");
    internal const int MaxLogBytes = 256 * 1024;
    public static void Log(ActionLogEntry entry)
    {
        // Fixed status strings only; never log paths, titles, prompts, or UI trees.
        var line = $"{DateTimeOffset.Now:O}\t{entry.Target}\t{entry.Action.JsonKey()}\t[{entry.AttemptId:N}] {entry.Result}\t{entry.Milliseconds}ms{Environment.NewLine}";
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(Root);
                var path = Path.Combine(Root, "actions.log");
                if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(line) > MaxLogBytes)
                    File.WriteAllText(path, "");
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
