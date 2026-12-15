namespace AiKeypad;

internal sealed class WorkChangeSignal : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    internal WorkChangeSignal(WorkMonitorPaths paths, Action pulse)
    {
        var databases = new[] { paths.CodexDatabase, paths.NimDatabase }.Where(path => !string.IsNullOrWhiteSpace(path));
        var files = databases.SelectMany(path => new[] { path, path + "-wal" }).Append(paths.Routing);
        foreach (var group in files.Where(path => !string.IsNullOrWhiteSpace(path)).GroupBy(path => Path.GetDirectoryName(path) ?? "", StringComparer.OrdinalIgnoreCase))
            Watch(group.Key, group.Select(Path.GetFileName).OfType<string>().ToArray(), false, pulse);
        Watch(paths.ClaudeMetadata, ["local_*.json"], true, pulse);
        Watch(paths.ClaudeRuntime, ["*.json"], false, pulse);
        Watch(paths.ClaudeProjects, ["*.jsonl"], true, pulse);
        if (Path.GetDirectoryName(paths.CodexDatabase) is { Length: > 0 } codexRoot)
        {
            Watch(Path.Combine(codexRoot, "sessions"), ["*.jsonl"], true, pulse);
            Watch(Path.Combine(codexRoot, "archived_sessions"), ["*.jsonl"], false, pulse);
        }
    }

    private void Watch(string directory, string[] filters, bool recursive, Action pulse)
    {
        if (filters.Length == 0 || SafeFiles.FinalDirectory(directory) is not { } local) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new(local)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            foreach (var filter in filters) watcher.Filters.Add(filter);
            watcher.Changed += (_, _) => pulse();
            watcher.Created += (_, _) => pulse();
            watcher.Deleted += (_, _) => pulse();
            watcher.Renamed += (_, _) => pulse();
            watcher.Error += (_, _) => pulse();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is System.ComponentModel.Win32Exception)
        { watcher?.Dispose(); }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
    }
}
