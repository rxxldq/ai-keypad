using System.Text.Json;

namespace AiKeypad;

internal sealed class ClaudeProjects(string directory)
{
    private readonly Dictionary<string, (string Stamp, JsonElement Data)> _cache = new(StringComparer.OrdinalIgnoreCase);
    internal static string? ProjectPath(string? cwd)
    {
        if (!SafeFiles.IsLocalAbsolute(cwd)) return null;
        var path = ProjectCatalog.NormalizePath(cwd);
        if (path is null || path.Contains("scratch-workspaces", StringComparison.OrdinalIgnoreCase)) return null;
        if (path.TrimEnd('\\').Equals(Path.GetPathRoot(path)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
            path.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)) return null;
        if (SafeFiles.FinalDirectory(path) is null) return null;
        // A git worktree's commondir points to the original repository's .git directory. Both files are read through
        // SafeFiles (local, inside their root after links are resolved) and the answer must be a local directory.
        try
        {
            using var git = SafeFiles.OpenUnder(path, Path.Combine(path, ".git"));
            var line = git is null ? null : new StreamReader(git).ReadLine();
            if (line?.StartsWith("gitdir: ", StringComparison.Ordinal) == true)
            {
                var gitdir = Path.GetFullPath(line[8..].Trim(), path);
                using var common = SafeFiles.OpenUnder(gitdir, Path.Combine(gitdir, "commondir"));
                var target = common is null ? null : new StreamReader(common).ReadLine()?.Trim();
                if (!string.IsNullOrEmpty(target) && SafeFiles.FinalDirectory(Path.GetFullPath(target, gitdir)) is { } original
                    && Path.GetFileName(original).Equals(".git", StringComparison.OrdinalIgnoreCase)) path = Path.GetDirectoryName(original)!;
            }
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        return path;
    }
    internal IReadOnlyList<ProjectEntry> Read()
    {
        if (SafeFiles.FinalDirectory(directory) is not { } local) return [];
        var projects = new List<ProjectEntry>();
        var files = ClaudeFiles.List(local).Take(512).ToArray();
        foreach (var file in files)
        {
            _cache.TryGetValue(file, out var cached);
            try
            {
                var stamp = LocalStamp.File(file);
                if (cached.Stamp != stamp)
                {
                    var data = ClaudeConversationSource.ReadMetadata(file, "sessionId", "cwd", "workingDirectory", "lastActivityAt", "isArchived");
                    if (!ClaudeFiles.HasSessionId(data)) throw new JsonException();
                    _cache[file] = cached = (stamp, data);
                }
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
            try
            {
                if (WorkMonitorJson.S(cached.Data, "isArchived") is "True" or "true" or "1") continue;
                var cwd = WorkMonitorJson.S(cached.Data, "cwd");
                var path = ProjectPath(cwd.Length > 0 ? cwd : WorkMonitorJson.S(cached.Data, "workingDirectory"));
                if (path is null) continue;
                projects.Add(new(TargetApp.Claude, path, Path.GetFileName(path), [], path, ConversationRules.Time(WorkMonitorJson.S(cached.Data, "lastActivityAt")), true));
            }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        }
        foreach (var old in _cache.Keys.Except(files, StringComparer.OrdinalIgnoreCase).ToArray()) _cache.Remove(old);
        return projects.GroupBy(p => p.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderByDescending(p => p.LastUsed).First()).ToArray();
    }
    internal static IEnumerable<ProjectEntry> Merge(IEnumerable<ProjectEntry> manual, IEnumerable<ProjectEntry> discovered)
    {
        var list = manual.ToList();
        foreach (var p in discovered)
        {
            var index = list.FindIndex(m => m.App == TargetApp.Claude && m.Path is not null && string.Equals(ProjectCatalog.NormalizePath(m.Path), p.Path, StringComparison.OrdinalIgnoreCase));
            if (index < 0) list.Add(p); else list[index] = list[index] with { LastUsed = p.LastUsed > list[index].LastUsed ? p.LastUsed : list[index].LastUsed, DirectoryExists = p.DirectoryExists };
        }
        return list;
    }
}
