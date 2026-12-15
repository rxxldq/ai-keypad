using System.IO;

namespace AiKeypad.Tests;

// General perf 1: timestamp-only lookups reuse the resolved parent directory for at most 30 seconds;
// every path that opens a file still performs the full check.
public sealed class GeneralPerf1Tests : IDisposable
{
    private readonly ServiceFiles f = new();
    private readonly List<string> _links = [];
    private DateTime _now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        foreach (var link in _links) if (Directory.Exists(link)) Directory.Delete(link);
        f.Dispose();
    }
    private StampParentCache NewCache(int capacity = 256) => new(() => _now, capacity);
    private void Junction(string link, string target)
    {
        if (Directory.Exists(link)) Directory.Delete(link);
        _links.Add(link);
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit(); Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void ManyFilesInOneDirectoryResolveTheParentOnce()
    {
        var dir = Directory.CreateDirectory(f.FilePath("many")).FullName;
        var cache = NewCache();
        for (var i = 0; i < 20; i++)
        {
            var file = Path.Combine(dir, $"f{i}.jsonl"); File.WriteAllText(file, "x");
            Assert.Equal(SafeFiles.LocalFile(file), SafeFiles.LocalStampFile(file, cache: cache), ignoreCase: true);
        }
        Assert.Equal(1, cache.Resolutions);
    }

    [Fact]
    public void ParentIsResolvedAgainAfterThirtySecondsAndFollowsTheNewTarget()
    {
        var a = Directory.CreateDirectory(f.FilePath("a")).FullName; var b = Directory.CreateDirectory(f.FilePath("b")).FullName;
        File.WriteAllText(Path.Combine(a, "x.json"), "1"); File.WriteAllText(Path.Combine(b, "x.json"), "2");
        var link = f.FilePath("link"); Junction(link, a);
        var cache = NewCache();
        Assert.Equal(Path.Combine(a, "x.json"), SafeFiles.LocalStampFile(Path.Combine(link, "x.json"), cache: cache), ignoreCase: true);
        Junction(link, b);
        _now = _now.AddSeconds(29);
        Assert.Equal(Path.Combine(a, "x.json"), SafeFiles.LocalStampFile(Path.Combine(link, "x.json"), cache: cache), ignoreCase: true);
        Assert.Equal(1, cache.Resolutions);
        _now = _now.AddSeconds(2);
        Assert.Equal(Path.Combine(b, "x.json"), SafeFiles.LocalStampFile(Path.Combine(link, "x.json"), cache: cache), ignoreCase: true);
        Assert.Equal(2, cache.Resolutions);
    }

    [Fact]
    public void ACachedParentNeverAllowsOpeningAfterTheDirectoryMoved()
    {
        var a = Directory.CreateDirectory(f.FilePath("a")).FullName;
        File.WriteAllText(Path.Combine(a, "x.jsonl"), "{}");
        var link = f.FilePath("link"); Junction(link, a);
        var path = Path.Combine(link, "x.jsonl");
        var cache = NewCache();
        using (SafeFiles.OpenLocal(path)) { }
        SafeFiles.LocalStampFile(path, cache: cache);
        Directory.Delete(a, true);                                 // the link now points at nothing
        Assert.ThrowsAny<IOException>(() => SafeFiles.LocalStampFile(path, cache: cache));   // the file itself is still checked; the parent comes from the cache
        Assert.Equal(1, cache.Resolutions);
        Assert.ThrowsAny<IOException>(() => SafeFiles.OpenLocal(path));
        Assert.ThrowsAny<IOException>(() => SafeFiles.LocalDatabase(path));
    }

    [Fact]
    public void FailedResolutionIsNotCached()
    {
        var cache = NewCache();
        var missing = f.FilePath("nodir") + @"\x.json";
        Assert.ThrowsAny<IOException>(() => SafeFiles.LocalStampFile(missing, cache: cache));
        Directory.CreateDirectory(f.FilePath("nodir")); File.WriteAllText(missing, "1");
        Assert.Equal(missing, SafeFiles.LocalStampFile(missing, cache: cache), ignoreCase: true);
    }

    [Fact]
    public void CapacityIsBounded()
    {
        var cache = NewCache(capacity: 3);
        for (var i = 0; i < 10; i++)
        {
            var dir = Directory.CreateDirectory(f.FilePath("d" + i)).FullName; File.WriteAllText(Path.Combine(dir, "x"), "1");
            SafeFiles.LocalStampFile(Path.Combine(dir, "x"), cache: cache);
        }
        Assert.True(cache.Count <= 3);
    }

    [Fact]
    public void MissingPrivateRelativeAndWrongExtensionBehaveLikeLocalFile()
    {
        var dir = Directory.CreateDirectory(f.FilePath("same")).FullName;
        File.WriteAllText(Path.Combine(dir, "auth.json"), "{}"); File.WriteAllText(Path.Combine(dir, "a.txt"), "1");
        var cache = NewCache();
        foreach (var (path, ext) in new (string, string?)[] { (Path.Combine(dir, "gone.json"), null), (Path.Combine(dir, "auth.json"), null),
                     (Path.Combine(dir, ".credentials.json"), null), (@"rel\a.txt", null), (Path.Combine(dir, "a.txt"), ".jsonl"), (@"\\server\share\a.txt", null) })
        {
            var expected = Record.Exception(() => SafeFiles.LocalFile(path, ext));
            var actual = Record.Exception(() => SafeFiles.LocalStampFile(path, ext, cache));
            Assert.NotNull(expected);
            Assert.Equal(expected!.GetType(), actual?.GetType());
        }
        Assert.Equal(SafeFiles.LocalFile(Path.Combine(dir, "a.txt")), SafeFiles.LocalStampFile(Path.Combine(dir, "a.txt"), null, cache), ignoreCase: true);
    }

    [Fact]
    public void ALinkAsTheFileItselfFallsBackToTheFullCheck()
    {
        var a = Directory.CreateDirectory(f.FilePath("a")).FullName;
        var dir = Directory.CreateDirectory(f.FilePath("holder")).FullName;
        var link = Path.Combine(dir, "self"); Junction(link, a);
        var cache = NewCache();
        Assert.Equal(SafeFiles.LocalFile(link), SafeFiles.LocalStampFile(link, cache: cache), ignoreCase: true);
        Assert.Equal(a, SafeFiles.LocalStampFile(link, cache: cache), ignoreCase: true);
    }

    [Fact]
    public void LocalStampStillReportsMissingAndChanges()
    {
        var dir = Directory.CreateDirectory(f.FilePath("stamp")).FullName; var file = Path.Combine(dir, "x.json");
        Assert.Equal("missing", LocalStamp.File(file));
        File.WriteAllText(file, "1"); var first = LocalStamp.File(file);
        Assert.NotEqual("missing", first);
        File.WriteAllText(file, "12345"); Assert.NotEqual(first, LocalStamp.File(file));
    }
}
