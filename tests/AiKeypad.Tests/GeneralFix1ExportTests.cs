using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AiKeypad.Tests;

public sealed class GeneralFix1ExportTests
{
    private static string Repo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "build.ps1"))) dir = dir.Parent!;
        return dir.FullName;
    }

    private static async Task<(int Code, string Text)> Run(string script, Dictionary<string, string>? environment, params string[] args)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script }.Concat(args)) start.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    [Fact]
    public async Task ReleaseCheckAllowsOnlyTheExactPublicContactInTextAndBinaries()
    {
        using var files = new ServiceFiles();
        var publicAddress = "rxxldq@gmail.com";
        var text = files.FilePath("NOTICE");
        var binary = files.FilePath("AiKeypad.dll");
        var script = Path.Combine(Repo(), "scripts", "release-check.ps1");
        File.WriteAllText(text, publicAddress);
        File.WriteAllBytes(binary, Encoding.Unicode.GetBytes(publicAddress + "\0"));
        var allowed = await Run(script, null, "-Path", files.Root);
        Assert.Equal(0, allowed.Code);
        var other = publicAddress + ".invalid";
        File.WriteAllText(text, other);
        File.WriteAllBytes(binary, Encoding.Unicode.GetBytes(other + "\0"));
        var rejected = await Run(script, null, "-Path", files.Root);
        Assert.NotEqual(0, rejected.Code);
        Assert.Contains("NOTICE:1: e-mail address", rejected.Text);
        Assert.Contains("AiKeypad.dll: e-mail address inside binary", rejected.Text);
    }

    [Fact]
    public async Task ReleaseCheckRejectsPrivateEntryNamesAndEmbeddedResources()
    {
        using var files = new ServiceFiles();
        var path = Directory.CreateDirectory(files.FilePath("source")).FullName;
        var zip = files.FilePath("package.zip");
        var syntheticMail = string.Concat("fixture", "@", "example.invalid");
        File.WriteAllText(Path.Combine(path, syntheticMail + ".bin"), "harmless");
        File.WriteAllText(Path.Combine(path, "app.csproj"), """<Project><ItemGroup><EmbeddedResource Include="fixture.bin" /></ItemGroup></Project>""");
        File.WriteAllText(Path.Combine(path, "fixture.bin"), syntheticMail, Encoding.Unicode);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry("app/" + syntheticMail + "/");
            using var binary = archive.CreateEntry("app/AiKeypad.dll").Open();
            binary.Write(Encoding.Unicode.GetBytes(syntheticMail + "\0" + "review" + "-99"));
        }
        // The internal names come from a word list; the test supplies its own so that it does not depend on the local file.
        var words = files.Json("words.json", new { internalDocumentNames = new[] { @"review-\d" } });
        var result = await Run(Path.Combine(Repo(), "scripts", "release-check.ps1"), null, "-Path", path, "-Zip", zip, "-WordList", words);
        Assert.NotEqual(0, result.Code);
        Assert.Contains(syntheticMail + ".bin", result.Text);
        Assert.Contains("fixture.bin", result.Text);
        Assert.Contains(syntheticMail + "/", result.Text);
        Assert.Contains("e-mail address inside binary", result.Text);
        Assert.Contains("internal document name inside binary", result.Text);
    }

    [Fact]
    public async Task ReleaseCheckRejectsSecretPatternsInOwnBinariesAndResources()
    {
        using var files = new ServiceFiles();
        var source = Directory.CreateDirectory(files.FilePath("source")).FullName;
        var zip = files.FilePath("package.zip");
        var marker = string.Concat("gh", "p_", new string('X', 24));
        File.WriteAllBytes(Path.Combine(source, "AiKeypad.exe"), Encoding.UTF8.GetBytes(marker));
        File.WriteAllText(Path.Combine(source, "app.csproj"), """<Project><ItemGroup><EmbeddedResource Include="fixture.bin" /></ItemGroup></Project>""");
        File.WriteAllBytes(Path.Combine(source, "fixture.bin"), Encoding.Unicode.GetBytes(marker));
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var binary = archive.CreateEntry("app/AiKeypad.dll").Open())
            binary.Write([0, .. Encoding.Unicode.GetBytes(marker)]);

        var result = await Run(Path.Combine(Repo(), "scripts", "release-check.ps1"), null, "-Path", source, "-Zip", zip);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("AiKeypad.exe: secret-looking string inside binary", result.Text);
        Assert.Contains("fixture.bin: secret-looking string inside binary", result.Text);
        Assert.Contains("app/AiKeypad.dll: secret-looking string inside binary", result.Text);
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData("missing")]
    [InlineData("zip-failure")]
    [InlineData("default")]
    [InlineData("skip")]
    [InlineData(".artifacts/preview.png")]
    [InlineData(".artifacts/fixture.txt")]
    [InlineData("assets/preview.ico")]
    [InlineData("docs/other.md")]
    [InlineData("scripts/extra.ps1")]
    [InlineData("other.json")]
    [InlineData("src/AiKeypad/preview.png")]
    [InlineData("tests/AiKeypad.Tests/preview.jpg")]
    [InlineData("src/AiKeypad/bin/cache.json")]
    public async Task ExportPublishesOnlyAfterAllChecksAndRunsTestsByDefault(string scenario)
    {
        using var files = new ServiceFiles();
        var fixture = Directory.CreateDirectory(files.FilePath("fixture")).FullName;
        var output = Directory.CreateDirectory(files.FilePath("output")).FullName;
        foreach (var part in new[] { "scripts", "src/AiKeypad", "tests/AiKeypad.Tests", "docs" })
            Directory.CreateDirectory(Path.Combine(fixture, part));

        string[] listed = ["Version.props", "README.md", "README.zh-CN.md", "SOURCE.md", "LICENSE",
            "docs/quota-setup.md", "docs/quota-setup.en.md", "scripts/public-files.txt", "src/AiKeypad/fixture.cs"];
        File.Copy(Path.Combine(Repo(), "scripts", "export-public.ps1"), Path.Combine(fixture, "scripts", "export-public.ps1"));
        foreach (var file in listed) File.WriteAllText(Path.Combine(fixture, file), "fixture");
        var forbiddenEntry = scenario.Contains('.') ? scenario : null;
        if (forbiddenEntry is not null)
        {
            var extra = Path.Combine(fixture, forbiddenEntry);
            Directory.CreateDirectory(Path.GetDirectoryName(extra)!);
            File.WriteAllText(extra, "synthetic fixture");
        }
        File.WriteAllLines(Path.Combine(fixture, "scripts", "public-files.txt"), forbiddenEntry is null ? listed : [.. listed, forbiddenEntry]);
        File.WriteAllText(Path.Combine(fixture, "Version.props"), "<Project><PropertyGroup><Version>1.2.3</Version></PropertyGroup></Project>");
        if (scenario == "unexpected") File.WriteAllText(Path.Combine(fixture, "src", "AiKeypad", "unexpected.bin"), "fixture");
        if (scenario == "missing") File.Delete(Path.Combine(fixture, "src", "AiKeypad", "fixture.cs"));
        File.WriteAllText(Path.Combine(fixture, "scripts", "release-check.ps1"), """
            param([string] $Path, [string] $Zip)
            if ($Zip -and $env:FIXTURE_FAIL_ZIP -eq 'yes') { exit 3 }
            exit 0
            """);
        var fakeSdk = files.FilePath("fixture-sdk.ps1");
        var invocations = files.FilePath("invocations.txt");
        File.WriteAllText(fakeSdk, """
            Add-Content -LiteralPath $env:FIXTURE_INVOCATIONS -Value $args[0]
            if ($args[0] -eq 'publish') {
                $target = $args[[array]::IndexOf($args, '-o') + 1]
                New-Item -ItemType Directory -Path $target | Out-Null
                Set-Content -LiteralPath (Join-Path $target 'AiKeypad.exe') -Value 'fixture'
            }
            $global:LASTEXITCODE = 0
            """);
        var env = new Dictionary<string, string>
        {
            ["AIKEYPAD_DOTNET"] = fakeSdk, ["FIXTURE_INVOCATIONS"] = invocations,
            ["FIXTURE_FAIL_ZIP"] = scenario == "zip-failure" ? "yes" : "no"
        };
        var args = new List<string> { "-Output", output };
        if (scenario == "skip") args.Add("-SkipTests");
        var run = await Run(Path.Combine(fixture, "scripts", "export-public.ps1"), env, args.ToArray());
        if (forbiddenEntry is not null)
        {
            Assert.NotEqual(0, run.Code);
            Assert.Contains(forbiddenEntry, run.Text);
            Assert.Empty(Directory.GetFileSystemEntries(output));
            Assert.False(File.Exists(invocations));
            return;
        }
        if (scenario is "unexpected" or "missing" or "zip-failure")
        {
            Assert.NotEqual(0, run.Code);
            Assert.Empty(Directory.GetFileSystemEntries(output));
            if (scenario == "unexpected") Assert.Contains("unexpected.bin", run.Text);
            if (scenario == "missing") Assert.Contains("fixture.cs", run.Text);
            if (scenario == "zip-failure") Assert.Contains("check failed on the zip", run.Text);
            return;
        }
        Assert.True(run.Code == 0, run.Text);
        var calls = File.ReadAllLines(invocations);
        Assert.Equal(scenario == "default", calls.Contains("test"));
        var package = Assert.Single(Directory.GetFiles(output, "*.zip"));
        Assert.Equal(scenario == "skip", package.EndsWith("-untested.zip", StringComparison.Ordinal));
        using var zip = ZipFile.OpenRead(package);
        Assert.Contains(zip.Entries, e => e.FullName.EndsWith("/docs/quota-setup.md", StringComparison.Ordinal));
        Assert.Contains(zip.Entries, e => e.FullName.EndsWith("/docs/quota-setup.en.md", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(output, "SHA256SUMS.txt")));
    }
}
