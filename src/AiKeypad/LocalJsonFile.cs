using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiKeypad;

internal static class LocalJsonFile
{
    internal static byte[]? Read(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static JsonNode? Parse(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes));
        return JsonNode.Parse(reader.ReadToEnd());
    }

    internal static bool Failure(Exception e) =>
        e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException;

    internal static void Write(string path, byte[]? original, JsonObject document)
    {
        var next = Encoding.UTF8.GetBytes(document.ToJsonString(new() { WriteIndented = true }));
        if (!Replace(path, original, next, () => Read(path))) throw new IOException("The file changed during save.");
    }

    internal static bool Replace(string path, byte[]? original, byte[] next, Func<byte[]?> read, bool retainBackup = false,
        Action? beforeReplace = null, Action? beforeRollback = null, Action? afterReplace = null)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var stale = Directory.GetFiles(directory, Path.GetFileName(path) + ".*.tmp*")
            .Where(file => IsOwnTemporary(path, file)).ToArray();
        var temporary = TemporaryName(path);
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(next);
            if (!Equal(read(), original)) return false;
            beforeReplace?.Invoke();
            if (original is null)
            {
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { return false; }
                afterReplace?.Invoke();
            }
            else
            {
                var displaced = temporary + ".previous";
                try { File.Replace(temporary, path, displaced); }
                catch (FileNotFoundException) when (!File.Exists(displaced) && !File.Exists(path)) { return false; }
                afterReplace?.Invoke();
                if (!Fingerprint(displaced).AsSpan().SequenceEqual(SHA256.HashData(original)))
                {
                    try { RollBack(path, displaced, SHA256.HashData(next), read, beforeRollback); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    return false;
                }
                if (retainBackup)
                {
                    var backup = path + ".aikeypad-" + Guid.NewGuid().ToString("N") + ".bak";
                    File.Move(displaced, backup);
                    try { File.SetLastWriteTimeUtc(backup, DateTime.UtcNow); }
                    catch (Exception e) when (Failure(e)) { }
                }
                else DeleteTemporary(displaced);
            }
            foreach (var file in stale) DeleteTemporary(file);
            return true;
        }
        finally { DeleteTemporary(temporary); }
    }

    private static void RollBack(string path, string restore, byte[] installed, Func<byte[]?> read, Action? beforeRollback)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (read() is not { } current || !SHA256.HashData(current).AsSpan().SequenceEqual(installed)) return;
            var restoring = Fingerprint(restore);
            var displaced = TemporaryName(path) + ".previous";
            beforeRollback?.Invoke();
            try { File.Replace(restore, path, displaced); }
            catch (FileNotFoundException) when (!File.Exists(displaced) && !File.Exists(path)) { return; }
            if (Fingerprint(displaced).AsSpan().SequenceEqual(installed))
            {
                DeleteTemporary(displaced);
                return;
            }
            // The replacement displaced a later write. Treat that version as the next one to restore.
            restore = displaced;
            installed = restoring;
        }
    }

    private static bool Equal(byte[]? first, byte[]? second) =>
        first is null ? second is null : second is not null && first.AsSpan().SequenceEqual(second);

    private static byte[] Fingerprint(string path)
    {
        using var file = TranscriptLines.Open(path);
        return SHA256.HashData(file);
    }

    private static string TemporaryName(string path) => path + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static bool IsOwnTemporary(string path, string file)
    {
        var suffix = file.AsSpan(path.Length + 1);
        if (suffix.Length <= 32 || !Guid.TryParseExact(suffix[..32], "N", out var id) ||
            !suffix[..32].SequenceEqual(id.ToString("N")) ||
            !suffix[32..].SequenceEqual(".tmp") && !suffix[32..].SequenceEqual(".tmp.previous")) return false;
        try { return (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
