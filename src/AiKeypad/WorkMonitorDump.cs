using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiKeypad;

internal static class WorkMonitorDump
{
    // Runs before App/single-instance initialization. The only disk output is explicitly requested.
    internal static bool TryRun(string[] args, WorkMonitorPaths? paths = null)
    {
        if (!args.Any(a => a.Equals("--dump-work", StringComparison.OrdinalIgnoreCase))) return false;
        if (args.Length != 2 || !args[0].Equals("--dump-work", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(args[1]))
        { Environment.ExitCode = 2; return true; }
        try
        {
            var snapshot = new WorkMonitorCollector(paths ?? WorkMonitorPaths.Default).Read();
            Write(args[1], WorkDivision.Build(snapshot, DateTimeOffset.UtcNow)); Environment.ExitCode = 0;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException)
        { Environment.ExitCode = 1; } // Do not log a path, title or source contents.
        return true;
    }
    internal static void Write(string output, System.Collections.Immutable.ImmutableArray<WorkGroup> groups)
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        // CreateNew prevents accidentally overwriting a transcript, DB or user document.
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(JsonSerializer.Serialize(groups, options));
    }
}
