using System.Text.RegularExpressions;

namespace AiKeypad;

public sealed record NewProjectPlan(string Name, string Root, string Folder);
public sealed record OpenResult(bool Success, string Status);

public static class NewProjectPlanner
{
    public static string DefaultRoot => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);
    private const int MaxNameLength = 80;
    private static string Shorten(string name, int length)
    {
        if (name.Length <= length) return name;
        if (char.IsHighSurrogate(name[length - 1])) length--;
        return name[..length].TrimEnd('.', ' ');
    }
    public static string CleanName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToHashSet();
        var name = new string(value.Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray()).Trim().TrimEnd('.', ' ');
        name = Shorten(name, MaxNameLength);
        if (name is "" or "." or "..") name = Loc.Get("newproject.defaultName");
        if (Regex.IsMatch(name.Split('.')[0], @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            name = "_" + Shorten(name, MaxNameLength - 1);
        return name;
    }
    public static string NameFromInput(string input)
    {
        var name = input.Trim();
        foreach (var word in new[] { "我想", "想要", "帮我", "做一个", "开发一个", "创建一个", "大项目", "大 project", "从零", "一下", "请", "我" }) name = name.Replace(word, "", StringComparison.OrdinalIgnoreCase);
        return CleanName(name.Trim(' ', '。', '！', '？', '.', '!', '?'));
    }
    public static NewProjectPlan Plan(string name, string configuredRoot, IEnumerable<ProjectEntry> existing)
    {
        var root = ProjectCatalog.NormalizePath(configuredRoot) ?? DefaultRoot;
        if (!Directory.Exists(root))
        {
            var fallback = existing.Where(p => p.App == TargetApp.Nimbalyst && p.DirectoryExists == true && p.Path is not null)
                .Select(p => Path.GetDirectoryName(p.Path!)).OfType<string>().Where(Directory.Exists)
                .GroupBy(p => p, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.Key;
            root = fallback ?? root;
        }
        name = CleanName(name); var candidate = Path.Combine(root, name); var suffix = 2;
        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            var ending = "-" + suffix++.ToString(System.Globalization.CultureInfo.InvariantCulture);
            candidate = Path.Combine(root, Shorten(name, MaxNameLength - ending.Length) + ending);
        }
        return new(Path.GetFileName(candidate), root, candidate);
    }
    // The plan that will be created is always read back from the folder shown to the user, so name and folder cannot disagree.
    public static NewProjectPlan? FromFolder(string? folderText)
    {
        var folder = ProjectCatalog.NormalizePath(folderText);
        var root = folder is null ? null : Path.GetDirectoryName(folder);
        return folder is null || root is null ? null : new(Path.GetFileName(folder), root, folder);
    }
    // The explicit confirmation parameter must be supplied by a future UI's click/Enter handler.
    // Planning, editing, highlighting and recommending never call this method.
    public static Task<OpenResult> CreateAsync(NewProjectPlan plan, string input, bool confirmed, DateTimeOffset now, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (!confirmed) return new OpenResult(false, Loc.Get("newproject.notConfirmed"));
        if (input.Length > 4000) return new OpenResult(false, Loc.Get("open.tooLong"));
        var root = ProjectCatalog.NormalizePath(plan.Root); var folder = ProjectCatalog.NormalizePath(plan.Folder);
        if (root is null || folder is null || !string.Equals(Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(folder), CleanName(plan.Name), StringComparison.Ordinal) || IsApplicationDirectory(folder)) return new OpenResult(false, Loc.Get("newproject.badPath"));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var ancestor = folder; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                if (Directory.Exists(ancestor) && (File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0) return new OpenResult(false, Loc.Get("newproject.linkedPath"));
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) return new OpenResult(false, Loc.Get("newproject.notEmpty"));
            Directory.CreateDirectory(folder);
            using var file = new FileStream(Path.Combine(folder, Loc.Get("newproject.readmeFile")), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false));
            writer.Write(input); writer.Write("\n\n"); writer.Write(now.ToString("yyyy-MM-dd")); writer.Write('\n');
            return new OpenResult(true, Loc.Get("newproject.created"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new OpenResult(false, Loc.Get("newproject.createFailed")); }
    }, cancellationToken);
    private static bool IsApplicationDirectory(string folder)
    {
        var lower = folder.ToLowerInvariant().Replace('/', '\\');
        if (lower.Contains(@"\.codex\", StringComparison.Ordinal) || lower.Contains(@"\.claude\", StringComparison.Ordinal) || lower.Contains(@"\windowsapps\", StringComparison.Ordinal)) return true;
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return new[] { Path.Combine(roaming, "Claude"), Path.Combine(roaming, "@nimbalyst") }.Any(p => folder.Equals(p, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }
}
