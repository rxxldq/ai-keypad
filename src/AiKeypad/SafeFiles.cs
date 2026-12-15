using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AiKeypad;

// Short-lived, bounded, thread-safe memory of resolved parent directories for timestamp lookups. Failures are not stored.
internal sealed class StampParentCache(Func<DateTime>? clock = null, int capacity = 256)
{
    internal static readonly StampParentCache Shared = new();
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly Dictionary<string, (string Local, DateTime At)> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private int _resolutions;
    internal int Resolutions => Volatile.Read(ref _resolutions);
    internal int Count { get { lock (_gate) return _items.Count; } }

    internal string? Resolve(string parent, Func<string, string?> resolve)
    {
        var now = _clock();
        lock (_gate)
            if (_items.TryGetValue(parent, out var hit) && now - hit.At < Lifetime && now >= hit.At) return hit.Local;
        Interlocked.Increment(ref _resolutions);
        var local = resolve(parent);
        if (local is null) return null;
        lock (_gate)
        {
            if (_items.Count >= capacity && !_items.ContainsKey(parent)) _items.Clear();
            _items[parent] = (local, now);
        }
        return local;
    }
}

// The single gate for reading a file whose path came from a record (task card, stdin text, route card, .git/commondir).
// Check each component before opening its target; validate containment again on the resulting handle.
internal static class SafeFiles
{
    // Require an absolute drive path on local storage. Refuse UNC, device and mapped network paths.
    internal static bool IsLocalAbsolute(string? path, Func<char, DriveType>? driveKind = null, bool fixedOnly = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return false;
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':')) return false;
        try
        {
            var kind = driveKind is not null ? driveKind(path[0]) : new DriveInfo(path[..1]).DriveType;
            return kind == DriveType.Fixed || !fixedOnly && (kind is DriveType.Removable or DriveType.Ram);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    // Per-thread counters for tests: complete local-file checks, and the paths opened through OpenLocal when a log is set.
    [ThreadStatic] internal static int FullChecks;
    [ThreadStatic] internal static List<string>? OpenLog;

    internal static string LocalFile(string path, string? extension = null)
    {
        FullChecks++;
        if (!IsLocalAbsolute(path) || PrivateFile(path) ||
            (extension is not null && !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The path is not a supported local file.");
        var local = ResolveLocal(path, null) ?? throw new IOException("The path does not resolve locally.");
        if (PrivateFile(local)) throw new IOException("The file is excluded from local sources.");
        return local;
    }

    // For timestamp lookups only (never for opening): the parent directory's resolution is reused for up to 30 seconds;
    // the file's own level is checked every call, and a file that is itself a link takes the full LocalFile check.
    internal static string LocalStampFile(string path, string? extension = null, StampParentCache? cache = null) =>
        LocalStampInfo(path, extension, cache).FullName;

    // The same check, returning the file's info with its attributes already read (one system call serves the link test and the stamp).
    internal static FileInfo LocalStampInfo(string path, string? extension = null, StampParentCache? cache = null) =>
        LocalStampInfoOrNull(path, extension, cache) ?? throw new FileNotFoundException("The file does not exist.");

    // Null when the file does not exist: a missing file never takes the full check or throws.
    internal static FileInfo? LocalStampInfoOrNull(string path, string? extension = null, StampParentCache? cache = null)
    {
        // Only the path's shape is checked here; the drive type is checked when the parent is resolved (at most 30 seconds old).
        if (!IsLocalAbsolute(path, _ => DriveType.Fixed) || PrivateFile(path) ||
            (extension is not null && !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The path is not a supported local file.");
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        if (parent is null) return new FileInfo(LocalFile(path, extension));
        var local = (cache ?? StampParentCache.Shared).Resolve(parent, p => ResolveLocal(p, null)) ?? throw new IOException("The path does not resolve locally.");
        var info = new FileInfo(Path.Combine(local, Path.GetFileName(full)));
        var attributes = info.Attributes;
        if ((int)attributes == -1) return null;
        if ((attributes & FileAttributes.ReparsePoint) != 0) return new FileInfo(LocalFile(path, extension));
        if (PrivateFile(info.FullName)) throw new IOException("The file is excluded from local sources.");
        return info;
    }

    internal static FileStream OpenLocal(string path, string? extension = null)
    {
        OpenLog?.Add(path);
        var local = LocalFile(path, extension);
        var file = TranscriptLines.Open(local);
        var final = FinalPath(file.SafeFileHandle);
        if (final is not null && final.Equals(local, StringComparison.OrdinalIgnoreCase) && IsLocalAbsolute(final)) return file;
        file.Dispose();
        throw new IOException("The file changed location while opening.");
    }

    internal static string LocalDatabase(string path)
    {
        var database = LocalFile(path);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = database + suffix;
            try
            {
                if (!LocalFile(sidecar).Equals(sidecar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The database sidecar is redirected.");
            }
            catch (FileNotFoundException) { }
        }
        return database;
    }

    private static bool PrivateFile(string path) => Path.GetFileName(path).ToLowerInvariant() is "auth.json" or ".credentials.json";

    internal static void RequireLocalWriteTarget(string path)
    {
        if (ResolveLocal(path, null, allowMissing: true) is not { } local ||
            !local.Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The write target is redirected or is not local.");
    }

    // Opens `path` (absolute, or relative to `root`) for reading when it is a local file inside `root`. Null otherwise.
    internal static FileStream? OpenUnder(string root, string path, string? extension = null, Func<char, DriveType>? driveKind = null)
    {
        try
        {
            if (!IsLocalAbsolute(root, driveKind) || Path.IsPathRooted(path) && !IsLocalAbsolute(path, driveKind)) return null;
            var full = Path.GetFullPath(path, root);
            if (!IsLocalAbsolute(full, driveKind) || !Inside(root, full)) return null;
            if (extension is not null && !Path.GetExtension(full).Equals(extension, StringComparison.OrdinalIgnoreCase)) return null;
            var localRoot = ResolveLocal(root, driveKind);
            if (localRoot is null) return null;
            var localFile = ResolveLocal(Path.Combine(localRoot, Path.GetRelativePath(root, full)), driveKind);
            if (localFile is null || !Inside(localRoot, localFile) || PrivateFile(localFile)) return null;
            var finalRoot = OpenDirectory(localRoot, driveKind);
            if (finalRoot is null) return null;
            FileStream? file = null;
            try
            {
                file = TranscriptLines.Open(localFile);
                var finalFile = FinalPath(file.SafeFileHandle);
                if (finalFile is null || !Inside(finalRoot, finalFile) || !IsLocalAbsolute(finalFile, driveKind)) { file.Dispose(); return null; }
                var opened = file; file = null; return opened;
            }
            finally { file?.Dispose(); }
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException || e is ArgumentException) { return null; }
    }

    // The directory's own final path (junctions and links resolved), or null when it is not a local directory.
    internal static string? FinalDirectory(string directory, Func<char, DriveType>? driveKind = null)
    {
        try { return ResolveLocal(directory, driveKind) is { } local ? OpenDirectory(local, driveKind) : null; }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException) { return null; }
    }

    internal static string RequireLocalDirectory(string directory)
    {
        var local = ResolveLocal(directory, null) ?? throw new IOException("The directory does not resolve locally.");
        return OpenDirectory(local, null) ?? throw new IOException("The local directory cannot be opened.");
    }

    private static string? ResolveLocal(string path, Func<char, DriveType>? driveKind, int linksRemaining = 63, bool allowMissing = false)
    {
        if (!IsLocalAbsolute(path, driveKind)) return null;
        path = Path.GetFullPath(path);
        var root = Path.GetPathRoot(path)!;
        var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var prefix = root;
        for (var i = 0; i < parts.Length; i++)
        {
            prefix = Path.Combine(prefix, parts[i]);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(prefix); }
            catch (Exception e) when (allowMissing && e is FileNotFoundException or DirectoryNotFoundException) { return path; }
            if ((attributes & FileAttributes.ReparsePoint) == 0) continue;
            if (linksRemaining == 0) return null;
            var link = (attributes & FileAttributes.Directory) != 0
                ? Directory.ResolveLinkTarget(prefix, returnFinalTarget: false)
                : File.ResolveLinkTarget(prefix, returnFinalTarget: false);
            if (link is null || !IsLocalAbsolute(link.FullName, driveKind)) return null;
            var remainder = string.Join(Path.DirectorySeparatorChar, parts[(i + 1)..]);
            return ResolveLocal(Path.Combine(link.FullName, remainder), driveKind, linksRemaining - 1, allowMissing);
        }
        return prefix;
    }

    private static string? OpenDirectory(string directory, Func<char, DriveType>? driveKind)
    {
        if ((File.GetAttributes(directory) & FileAttributes.Directory) == 0) return null;
        using var handle = CreateFile(directory, 0, 7, 0, 3, 0x02000000 /* BACKUP_SEMANTICS */, 0);
        if (handle.IsInvalid) return null;
        var final = FinalPath(handle);
        return final is not null && IsLocalAbsolute(final, driveKind) ? final : null;
    }

    internal static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) return null;
        var text = buffer.ToString();
        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
        return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, int size, uint flags);
}
