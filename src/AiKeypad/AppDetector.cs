using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AiKeypad;

internal sealed class AppDetector(Func<string, bool> packageInstalled, Func<string, bool> executableExists,
    Func<string, bool> uninstallEntryExists, Func<string, IEnumerable<string>> directories,
    Func<string, string?> variable)
{
    internal static AppDetector Windows { get; } = new(PackageInstalled, ExecutableExists,
        UninstallEntryExists, VersionDirectories, Environment.GetEnvironmentVariable);

    // null preserves the whole previous inventory when any native probe fails.
    internal IReadOnlyList<AppDefinition>? Scan(IReadOnlyList<AppDefinition> catalog, string? foreground)
    {
        try
        {
            var running = Identify(catalog, foreground);
            return catalog.Where(app => app == running ||
                (app.PackageFamily is { } family && packageInstalled(family)) ||
                (app.UninstallNamePrefix is { } prefix && uninstallEntryExists(prefix)) ||
                (app.ExactPath is { } image && executableExists(image)) ||
                app.Paths.Any(InstalledPath)).ToArray();
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is Win32Exception or ExternalException ||
            e is EntryPointNotFoundException or DllNotFoundException or NotSupportedException)
        { return null; }
    }

    internal AppDefinition? Identify(IReadOnlyList<AppDefinition> catalog, string? path)
    {
        if (AppCatalog.Identify(catalog, path) is { } app) return app;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        return catalog.FirstOrDefault(app => app.Paths.Any(rule => MatchesPath(rule, path)));
    }

    private string? ExpandRoot(string rule)
    {
        var end = rule.IndexOf('%', 1);
        var root = variable(rule[1..end]);
        return string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ? null :
            Path.Combine(root, rule[(end + 2)..]);
    }

    private bool MatchesPath(string rule, string path)
    {
        var expanded = ExpandRoot(rule);
        if (expanded is null) return false;
        var marker = expanded.IndexOf("{version}", StringComparison.Ordinal);
        if (marker < 0) return expanded.Equals(path, StringComparison.OrdinalIgnoreCase);
        var start = expanded[..marker];
        var end = expanded[(marker + "{version}".Length)..];
        return path.Length > start.Length + end.Length &&
            path.StartsWith(start, StringComparison.OrdinalIgnoreCase) && path.EndsWith(end, StringComparison.OrdinalIgnoreCase) &&
            Version.TryParse(path[start.Length..^end.Length], out _);
    }

    private bool InstalledPath(string rule)
    {
        var expanded = ExpandRoot(rule);
        if (expanded is null) return false;
        var marker = expanded.IndexOf("{version}", StringComparison.Ordinal);
        if (marker < 0) return executableExists(expanded);
        var name = expanded[(marker + "{version}\\".Length)..];
        return directories(expanded[..marker]).Any(folder =>
            Version.TryParse(Path.GetFileName(folder), out _) && executableExists(Path.Combine(folder, name)));
    }

    private static bool PackageInstalled(string family)
    {
        uint count = 0, length = 0;
        var result = GetPackagesByPackageFamily(family, ref count, 0, ref length, 0);
        return result is 0 or 122 ? count != 0 : throw new Win32Exception(result);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, nint names, ref uint length, nint buffer);

    private static bool ExecutableExists(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) == 0; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static IEnumerable<string> VersionDirectories(string path)
    {
        try { return Directory.GetDirectories(path); }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal static bool MatchesUninstall(string? displayName, string? publisher, string prefix) =>
        displayName?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true &&
        !string.Equals(publisher, @"Google\Chrome", StringComparison.OrdinalIgnoreCase);

    private static bool UninstallEntryExists(string prefix)
    {
        foreach (var (hive, view) in new[] { (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) continue;
            foreach (var key in uninstall.GetSubKeyNames())
            {
                using var entry = uninstall.OpenSubKey(key);
                if (MatchesUninstall(entry?.GetValue("DisplayName") as string, entry?.GetValue("Publisher") as string, prefix)) return true;
            }
        }
        return false;
    }
}
