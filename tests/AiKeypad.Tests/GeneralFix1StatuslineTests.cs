using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AiKeypad.Tests;

public sealed class GeneralFix1StatuslineTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ClaudeSettingsKeepsAWriteBetweenComparisonAndReplacement(bool disabling, bool existing)
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        var state = files.FilePath("state");
        var executable = files.FilePath("AiKeypad.exe");
        if (existing) File.WriteAllText(path, """{"older":true}""");
        var store = new ClaudeStatuslineSettings(path, state);
        if (disabling) Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var external = disabling ? File.ReadAllText(path)[..^1] + ""","newer":true}""" : """{"newer":true}""";
        store = new ClaudeStatuslineSettings(path, state) { BeforeSettingsReplace = () => File.WriteAllText(path, external) };
        Assert.Equal(StatuslineChange.Conflict, disabling ? store.Disable() : store.Enable(executable, null));
        Assert.Equal(external, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("invocation-only")]
    [InlineData("active-before-settings")]
    [InlineData("settings-before-active-removal")]
    [InlineData("no-active")]
    [InlineData("no-invocation")]
    [InlineData("no-records")]
    public void ClaudeSettingsRecoversAtInterruptedWriteBoundaries(string boundary)
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        var state = files.FilePath("state");
        var active = Path.Combine(state, "claude-statusline-active.json");
        var executable = files.FilePath("AiKeypad.exe");
        const string original = """{"statusLine":{"type":"command","command":"echo \u0068ello"},"other":true}""";
        File.WriteAllText(path, original);
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var installed = File.ReadAllText(path);
        var invocation = Assert.Single(Directory.GetFiles(state, "claude-statusline-*.json"), file => file != active);
        if (boundary is "invocation-only" or "no-active" or "no-records") File.Delete(active);
        if (boundary is "no-invocation" or "no-records") File.Delete(invocation);
        if (boundary is "invocation-only" or "active-before-settings" or "settings-before-active-removal")
        {
            File.WriteAllText(path, original);
            Assert.False(store.IsInstalled);
            Assert.False(File.Exists(active));
            Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
            return;
        }
        Assert.True(store.IsInstalled);
        if (boundary == "no-records")
        {
            Assert.Equal(StatuslineChange.RecoveryMissing, store.Disable());
            Assert.Equal(installed, File.ReadAllText(path));
        }
        else
        {
            Assert.Equal(StatuslineChange.Changed, store.Disable());
            Assert.Equal(original, File.ReadAllText(path));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ClaudeStatuslineFallsBackInRealShellWhenExecutableIsMissing(bool gitBash, bool noOriginal)
    {
        using var files = new ServiceFiles();
        var bash = gitBash ? ClaudeStatuslineSettings.FindGitBash() : null;
        if (gitBash) Assert.NotNull(bash);
        var original = gitBash ? """
            cat
            printf '%s' 'a "quote" $slash\ and a space' >&2
            exit 37
            """ : """
            [Console]::OpenStandardInput().CopyTo([Console]::OpenStandardOutput())
            [Console]::Error.Write('a "quote" $slash\ and a space')
            exit 37
            """;
        var path = noOriginal ? files.Json("settings.json", new { other = true }) :
            files.Json("settings.json", new { statusLine = new { type = "command", command = original } });
        var store = new ClaudeStatuslineSettings(path, files.FilePath("state"));
        Assert.Equal(StatuslineChange.Changed, store.Enable(files.FilePath("space and ' quote/AiKeypad.exe"), bash));
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var command = json.RootElement.GetProperty("statusLine").GetProperty("command").GetString()!;
        var start = new ClaudeStatuslineInvocation("", command, bash).Child()!;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.UseShellExecute = false;
        using var child = Process.Start(start)!;
        var output = new MemoryStream();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stdout = child.StandardOutput.BaseStream.CopyToAsync(output, limit.Token);
        var stderr = child.StandardError.ReadToEndAsync(limit.Token);
        byte[] input = [32, 0, 0xc3, 0xa9, 13, 10];
        await child.StandardInput.BaseStream.WriteAsync(input, limit.Token);
        child.StandardInput.Close();
        await child.WaitForExitAsync(limit.Token);
        await stdout;
        Assert.Equal(noOriginal ? 0 : 37, child.ExitCode);
        Assert.Equal(noOriginal ? [] : input, output.ToArray());
        Assert.Equal(noOriginal ? "" : "a \"quote\" $slash\\ and a space", await stderr);
    }

    [Fact]
    public void ClaudeQuotaMenuRepairsMovedProgramAndKeepsRestoreAvailable()
    {
        using var files = new ServiceFiles();
        var path = files.Json("settings.json", new { statusLine = new { type = "command", command = "echo fixture" } });
        var store = new ClaudeStatuslineSettings(path, files.FilePath("state"));
        var previous = files.FilePath("previous/AiKeypad.exe");
        var current = files.FilePath("current/AiKeypad.exe");
        Assert.Equal(StatuslineChange.Changed, store.Enable(previous, null));
        Assert.Equal(new StatuslineMenu(true, true, true), store.Menu(current, desktopVisible: false));
        Assert.Equal(StatuslineChange.Changed, store.Repair(current));
        Assert.Equal(new StatuslineMenu(true, true, false), store.Menu(current, desktopVisible: false));
        Assert.Contains("/current/AiKeypad.exe", File.ReadAllText(path));
        Assert.True(store.IsInstalled);
        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.Contains("echo fixture", File.ReadAllText(path));
        Assert.Equal(new StatuslineMenu(true, false, false), store.Menu(current, desktopVisible: false));
    }

    [Fact]
    public void ClaudeStatuslineKeepsTheThreeNewestOwnBackupsAndOnlyReferencedInvocations()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        var state = Directory.CreateDirectory(files.FilePath("state")).FullName;
        var unrelated = path + ".aikeypad-external.bak";
        var unrelatedRecord = Path.Combine(state, "claude-statusline-external.json");
        File.WriteAllText(unrelated, "keep");
        File.WriteAllText(unrelatedRecord, "keep");
        var executable = files.FilePath("AiKeypad.exe");
        var store = new ClaudeStatuslineSettings(path, state);
        for (var sequence = 0; sequence < 5; sequence++)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { sequence }));
            Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
            if (sequence < 4) Assert.Equal(StatuslineChange.Changed, store.Disable());
        }

        var backups = Directory.GetFiles(files.Root, "settings.json.aikeypad-*.bak").Where(file => file != unrelated).ToArray();
        Assert.Equal(3, backups.Length);
        Assert.Equal(new[] { 3, 3, 4 }, backups.Select(file => JsonDocument.Parse(File.ReadAllText(file)).RootElement
            .GetProperty("sequence").GetInt32()).Order());
        Assert.Equal("keep", File.ReadAllText(unrelated));
        Assert.Equal("keep", File.ReadAllText(unrelatedRecord));
        Assert.Single(Directory.GetFiles(state, "claude-statusline-*.json"), file => file != unrelatedRecord &&
            !file.EndsWith("-active.json") && !file.EndsWith("-quota.json"));
        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.DoesNotContain(Directory.GetFiles(state, "claude-statusline-*.json"), file => file != unrelatedRecord && !file.EndsWith("-quota.json"));
    }

    [Fact]
    public void LockedClaudeSettingsStillForwardTheRecordedOriginalCommand()
    {
        using var files = new ServiceFiles();
        var path = files.Json("settings.json", new { statusLine = new { type = "command", command = "echo fixture" } });
        var state = files.FilePath("state");
        var store = new ClaudeStatuslineSettings(path, state);
        Assert.Equal(StatuslineChange.Changed, store.Enable(files.FilePath("AiKeypad.exe"), null));
        var record = Assert.Single(Directory.GetFiles(state, "claude-statusline-*.json"), file => !file.EndsWith("-active.json"));
        var id = Guid.ParseExact(Path.GetFileNameWithoutExtension(record)["claude-statusline-".Length..], "N");
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var invocation = store.Invocation(id);
        Assert.NotNull(invocation);
        Assert.Equal("echo fixture", invocation.OriginalCommand);
        Assert.False(invocation.Active);
    }
}
