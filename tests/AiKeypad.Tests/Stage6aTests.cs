using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace AiKeypad.Tests;

[Collection("Presentation")]
public sealed class Stage6aTests
{
    [Fact]
    public void LegacySettingsDefaultToPortablePaths()
    {
        using var files = new ServiceFiles();
        var settings = new SettingsStore(files.Json("settings.json", new { theme = "blue", unknown = 7 })).Load();
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify), settings.NewProjectRoot);
        Assert.Empty(settings.QuotaSnapshotPath);
        Assert.Empty(settings.QuotaRefreshScript);
        Assert.Empty(settings.RoutingLogPath);
        Assert.True(settings.Division);
    }

    [Fact]
    public void DivisionAndPortableSettingsRoundTripWithoutLosingUnknownFields()
    {
        using var files = new ServiceFiles();
        var path = files.Json("settings.json", new { future = 71, features = new { futureToggle = "kept", division = false } });
        var store = new SettingsStore(path);
        Assert.False(store.Load().Division);
        var settings = new PanelSettings(NewProjectRoot: files.Root, QuotaSnapshotPath: files.FilePath("quota.json"),
            QuotaRefreshScript: files.FilePath("refresh.js"), RoutingLogPath: files.FilePath("routes.jsonl"), Division: false);
        store.Save(settings);
        Assert.Equal(settings, store.Load());
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(71, doc.RootElement.GetProperty("future").GetInt32());
        Assert.Equal("kept", doc.RootElement.GetProperty("features").GetProperty("futureToggle").GetString());
    }

    [Fact]
    public void MissingProjectListHasNoMachineProjects()
    {
        using var files = new ServiceFiles();
        Assert.Empty(new ProjectsStore(files.FilePath("projects.json")).Read().Projects);
    }

    [Fact]
    public void LegacyProjectListKeepsCustomEntriesAndUnknownFields()
    {
        using var files = new ServiceFiles();
        var path = files.Json("projects.json", new { future = true, projects = new[] { new { app = "Claude", name = "Fixture", future = 9 } } });
        var store = new ProjectsStore(path);
        var project = Assert.Single(store.Read().Projects);
        store.RecordChoice("fixture", project);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(doc.RootElement.GetProperty("future").GetBoolean());
        Assert.Equal(9, doc.RootElement.GetProperty("projects")[0].GetProperty("future").GetInt32());
        Assert.Equal("Fixture", Assert.Single(store.Read().Projects).Name);
    }

    [Fact]
    public void EmptyRoutingSourceDoesNotProduceNotice()
    {
        using var files = new ServiceFiles();
        var missing = files.FilePath("missing");
        var snapshot = new WorkMonitorCollector(new(missing, missing, missing, missing, missing, "")).Read();
        Assert.Empty(snapshot.Routes);
        Assert.DoesNotContain(snapshot.Notices, notice => notice.StartsWith("路由", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProgressModeKeepsPlanWithoutReadingOrWritingDivisionSources()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var rollout = files.FilePath("codex.jsonl");
        File.WriteAllLines(rollout, new[]
        {
            JsonSerializer.Serialize(new { type = "event_msg", timestamp = now, payload = new { type = "task_started", turn_id = "turn" } }),
            JsonSerializer.Serialize(new { type = "event_msg", timestamp = now, payload = new
                { type = "update_plan", turn_id = "turn", plan = new[] { new { step = "Review", status = "in_progress" } } } }),
            JsonSerializer.Serialize(new { type = "response_item", timestamp = now, payload = new
                { type = "function_call", name = "spawn_agent", call_id = "child", turn_id = "turn", arguments = "unreadable" } })
        });
        var db = files.Database("state.sqlite", "CREATE TABLE threads(id,title,rollout_path,recency_at_ms);" +
            $"INSERT INTO threads VALUES ('current','Current','{Sql(rollout)}',1);");
        var route = files.FilePath("routes.jsonl");
        File.WriteAllText(route, "{}\n");
        var missing = files.FilePath("missing");
        var cache = files.FilePath("dispatch.json");
        File.WriteAllText(cache, "fixture-only marker");
        var paths = new WorkMonitorPaths(db, missing, missing, missing, missing, route) { DispatchCache = cache };
        using var lockedRoute = new FileStream(route, FileMode.Open, FileAccess.Read, FileShare.None);
        await using var service = new WorkMonitorService(paths, progressOnly: true);
        var watched = new TaskCompletionSource<WorkMonitorSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += snapshot => watched.TrySetResult(snapshot);
        service.SetDetails(true);
        service.SetVisible(true);
        var snapshot = await watched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(snapshot.Details);
        Assert.Empty(snapshot.Routes);
        Assert.DoesNotContain(snapshot.Notices, notice => notice.StartsWith("路由", StringComparison.Ordinal) || notice.Contains("父子边"));
        var task = Assert.Single(snapshot.Tasks);
        Assert.Equal("Review", Assert.Single(task.Plan).Content);
        Assert.Empty(task.Dispatches);
        await service.DisposeAsync();
        Assert.False(service.IsPolling);
        Assert.Equal("fixture-only marker", File.ReadAllText(cache));
    }

    [Fact]
    public void DivisionRoundButtonAndExecutorsToggleWithoutLosingInlinePlan() => PresentationTests.Sta(() =>
    {
        var panel = Fixture.Panel();
        var key = Fixture.Groups.First(group => group.PlanTotal > 0 && group.Assignments.Length > 0).Key;
        panel.State.Toggle(key);
        var root = PresentationTests.RenderRoot(panel, panel.Width + 22);
        foreach (var enabled in new[] { true, false, true })
        {
            panel.DivisionEnabled = enabled;
            panel.Render();
            PresentationTests.Layout(root);
            var tree = PresentationTests.Tree(root).ToArray();
            Assert.Equal(enabled, tree.Any(node => AutomationProperties.GetName(node) == "任务与分工"));
            Assert.Contains(tree.OfType<TextBlock>(), node => node.Text == "看全部");
            Assert.Contains(tree.OfType<TextBlock>(), node => node.Text == Fixture.Groups.First(group => group.Key == key).PlanSteps[0].Text);
        }
    });

    [Fact]
    public async Task CodexQuotaPrefersNewestThreadAndUsesBoundedIncrementalTail()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var sessions = Directory.CreateDirectory(files.FilePath("sessions")).FullName;
        var older = Path.Combine(sessions, "rollout-old.jsonl");
        var latest = Path.Combine(sessions, "rollout-latest.jsonl");
        File.WriteAllText(older, QuotaRecord(now, 1, 2) + "\n");
        File.WriteAllText(latest, QuotaRecord(now.AddMinutes(-1), 10, 20) + "\n" + new string(' ', WorkMonitorJson.MaxBytes) + "\n");
        var db = files.Database("state.sqlite", "CREATE TABLE threads(id,rollout_path,recency_at_ms); " +
            $"INSERT INTO threads VALUES ('older','{Sql(older)}',1),('latest','{Sql(latest)}',2);");
        var service = new QuotaService("", null, () => now) { Codex = new(db, sessions) };
        Assert.Equal(99, (await service.ReadAsync()).Accounts[1].FiveHourRemaining);
        File.AppendAllText(latest, QuotaRecord(now.AddMinutes(-31), 25, 80) + "\n" + QuotaRecord(now.AddMinutes(-40), 99, 99) + "\n{bad}\n");
        var account = (await service.ReadAsync()).Accounts[1];
        Assert.Equal(75, account.FiveHourRemaining);
        Assert.Equal(20, account.WeeklyRemaining);
        Assert.True(account.Stale);
        Assert.Equal(31, account.AgeMinutes);
        File.AppendAllText(latest, QuotaRecord(now, 5, 15));
        Assert.Equal(75, (await service.ReadAsync()).Accounts[1].FiveHourRemaining);
        File.AppendAllText(latest, "\n");
        Assert.Equal(95, (await service.ReadAsync()).Accounts[1].FiveHourRemaining);
        File.AppendAllText(latest, QuotaRecord(now.AddSeconds(1), 5, 15, "api_key") + "\n");
        Assert.True((await service.ReadAsync()).Accounts[1].IsApi);
        Assert.Null(service.Current.Accounts[1].FiveHourRemaining);
        File.WriteAllText(latest, QuotaRecord(now.AddMinutes(-80), 5, 15) + "\n");
        var reset = (await service.ReadAsync()).Accounts[1];
        Assert.Null(reset.FiveHourRemaining);
        Assert.Null(reset.FiveHourResets);
    }

    [Fact]
    public async Task UserSnapshotWinsPerAccountAndCredentialNamesAreRefused()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var manual = files.Json("quota.json", new { claude = SnapshotRow(now, 10) });
        var local = files.Json("status.json", new { claude = SnapshotRow(now, 20) });
        var rollout = files.FilePath("rollout.jsonl");
        File.WriteAllText(rollout, QuotaRecord(now, 31, 40) + "\n");
        var db = files.Database("state.sqlite", "CREATE TABLE threads(id,rollout_path,recency_at_ms);" +
            $"INSERT INTO threads VALUES ('candidate','{Sql(rollout)}',1);");
        var service = new QuotaService(manual, null, () => now) { ClaudePath = local, Codex = new(db, files.Root) };
        Assert.Equal(new double?[] { 90, 69 }, (await service.RefreshAsync()).Accounts.Select(a => a.FiveHourRemaining));
        File.WriteAllText(manual, "{");
        Assert.Equal(80, (await service.ReadAsync()).Accounts[0].FiveHourRemaining);
        foreach (var name in new[] { "auth.json", ".credentials.json" })
        {
            var prohibited = files.Json(name, new { claude = SnapshotRow(now, 1) });
            Assert.Null(QuotaService.Read(prohibited, now).Accounts[0].FiveHourRemaining);
            using var denyRead = new FileStream(prohibited, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Null(QuotaService.Read(prohibited, now).Accounts[0].FiveHourRemaining);
        }
    }

    [Fact]
    public void ClaudeWrapAndRestorePreserveOriginalBytesAndConcurrentUnrelatedEdits()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        const string before = "{\r\n  \"statusLine\": { \"type\" : \"command\", \"command\":\"echo \\u0068ello\", \"padding\": 3 },\r\n  \"other\": true\r\n}\r\n";
        var executable = files.FilePath("Folder with a space's name/AiKeypad.exe");
        File.WriteAllText(path, before, new UTF8Encoding(true));
        var store = new ClaudeStatuslineSettings(path, files.FilePath("state"));
        Assert.Equal(StatuslineChange.Changed, store.Enable(executable, null));
        var enabled = File.ReadAllText(path);
        Assert.Contains("--claude-statusline", enabled);
        Assert.Contains("\"padding\": 3", enabled);
        var backup = Assert.Single(Directory.GetFiles(files.Root, "*.bak"));
        Assert.Equal(new byte[] { 0xef, 0xbb, 0xbf }, File.ReadAllBytes(backup)[..3]);
        Assert.Equal(before, File.ReadAllText(backup));
        File.WriteAllText(path, enabled.Replace("\"other\": true", "\"other\": false"), new UTF8Encoding(true));
        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.Equal(before.Replace("\"other\": true", "\"other\": false"), File.ReadAllText(path));
        Assert.False(store.IsInstalled);
    }

    [Fact]
    public void ClaudeRestoreLeavesAnEditedStatuslineAlone()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath("settings.json");
        var store = new ClaudeStatuslineSettings(path, files.FilePath("state"));
        Assert.Equal(StatuslineChange.Changed, store.Enable(files.FilePath("AiKeypad.exe"), null));
        var installed = File.ReadAllText(path);
        var edited = installed.Replace("AiKeypad.exe", "Other.exe");
        File.WriteAllText(path, edited);
        Assert.Equal(StatuslineChange.Conflict, store.Disable());
        Assert.Equal(edited, File.ReadAllText(path));
        File.WriteAllText(path, installed[..^1] + ", \"new\": 17}");
        Assert.Equal(StatuslineChange.Changed, store.Disable());
        Assert.Equal("{ \"new\": 17}", File.ReadAllText(path));
    }

    [Fact]
    public async Task ClaudeSavesOnlyQuotaAndPassesOriginalBytesAndExitCodeThrough()
    {
        using var files = new ServiceFiles();
        const string input = """
            {"secret":"fixture only","rate_limits":{"five_hour":{"used_percentage":25.5,"resets_at":4000000000},
            "seven_day":{"used_percentage":40,"resets_at":4000000100}}}
            """;
        var original = PowerShellFixture(files, """
            $data = [IO.MemoryStream]::new()
            [Console]::OpenStandardInput().CopyTo($data)
            $data.WriteTo([Console]::OpenStandardOutput())
            [Console]::Error.Write('fixture-stderr')
            exit 37
            """);
        var path = files.FilePath(ClaudeStatusline.QuotaFile);
        var bytes = Encoding.UTF8.GetBytes(input);
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        Assert.Equal(37, await ClaudeStatusline.RunAsync(new MemoryStream(bytes), output, error, path, original));
        Assert.Equal(bytes, output.ToArray());
        Assert.Equal("fixture-stderr", Encoding.UTF8.GetString(error.ToArray()));
        var snapshot = File.ReadAllText(path);
        Assert.DoesNotContain("secret", snapshot);
        Assert.Equal(74.5, QuotaService.Read(path, DateTimeOffset.UtcNow).Accounts[0].FiveHourRemaining);
        Assert.Equal(60, QuotaService.Read(path, DateTimeOffset.UtcNow).Accounts[0].WeeklyRemaining);
    }

    [Fact]
    public async Task ClaudeIgnoresBadMissingAndOversizedInputAndSavesBeforeChildTimeout()
    {
        using var files = new ServiceFiles();
        var path = files.FilePath(ClaudeStatusline.QuotaFile);
        foreach (var invalid in new[] { "{bad", "{}", new string('X', ClaudeStatusline.MaxInputBytes + 1) })
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(invalid));
            Assert.Equal(0, await ClaudeStatusline.RunAsync(input, Stream.Null, Stream.Null, path));
            Assert.False(File.Exists(path));
        }
        const string valid = """{"rate_limits":{"five_hour":{"used_percentage":3,"resets_at":4000000000}}}""";
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(valid));
        var original = PowerShellFixture(files, "Start-Sleep -Seconds 30");
        Assert.Equal(124, await ClaudeStatusline.RunAsync(data, Stream.Null, Stream.Null, path, original, TimeSpan.FromMilliseconds(200)));
        Assert.Equal(97, QuotaService.Read(path, DateTimeOffset.UtcNow).Accounts[0].FiveHourRemaining);
        const string api = """{"rate_limits":{"spend_limit":{"used_percentage":4}}}""";
        using var apiData = new MemoryStream(Encoding.UTF8.GetBytes(api));
        Assert.Equal(0, await ClaudeStatusline.RunAsync(apiData, Stream.Null, Stream.Null, path));
        var quota = new QuotaService("", null) { ClaudePath = path };
        Assert.True((await quota.ReadAsync()).Accounts[0].IsApi);
    }

    [Fact]
    public async Task ClaudeReplyWithoutSubscriptionLimitsHidesAnOlderSubscriptionSnapshot()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var path = files.Json(ClaudeStatusline.QuotaFile, new { claude = SnapshotRow(now, 25) });
        var service = new QuotaService("", null, () => now) { ClaudePath = path };
        Assert.Equal(75, (await service.ReadAsync()).Accounts[0].FiveHourRemaining);
        using var input = new MemoryStream("""{"cost":{"total_api_duration_ms":1800}}"""u8.ToArray());
        Assert.Equal(0, await ClaudeStatusline.RunAsync(input, Stream.Null, Stream.Null, path));
        Assert.Null((await service.ReadAsync()).Accounts[0].FiveHourRemaining);
    }

    private static ProcessStartInfo PowerShellFixture(ServiceFiles files, string script)
    {
        var path = files.FilePath("fixture.ps1");
        File.WriteAllText(path, script);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path })
            info.ArgumentList.Add(argument);
        return info;
    }

    private static string Sql(string path) => path.Replace("'", "''");

    private static object SnapshotRow(DateTimeOffset now, int used) =>
        new { five_hour = used, updated_at = now.ToUnixTimeSeconds(), resets = new { five_hour = now.AddHours(1).ToUnixTimeSeconds() } };

    [Fact]
    public void CodexQuotaColdSearchStopsAtFiveAndRetainsLastValueOnThreadSwitch()
    {
        using var files = new ServiceFiles();
        var now = DateTimeOffset.UtcNow;
        var paths = Enumerable.Range(1, 6).Select(i => files.FilePath($"rollout-{i}.jsonl")).ToArray();
        foreach (var path in paths) File.WriteAllText(path, "{}\n");
        File.WriteAllText(paths[0], QuotaRecord(now, 30, 40) + "\n");
        var db = files.Database("state.sqlite", "CREATE TABLE threads(id,rollout_path,recency_at_ms);" +
            string.Concat(paths.Select((path, i) => $"INSERT INTO threads VALUES ({i},'{Sql(path)}',{i});")));
        var empty = new CodexQuotaSource(db, files.Root);
        Assert.Null(empty.Read(default));
        File.WriteAllText(paths[1], QuotaRecord(now.AddMinutes(-31), 10, 20) + "\n");
        Assert.Null(empty.Read(default));
        var source = new CodexQuotaSource(db, files.Root);
        var previous = source.Read(default);
        Assert.Equal(90, previous?.FiveHourRemaining);
        File.Delete(paths[1]);
        Assert.Equal(previous, source.Read(default));
        File.AppendAllText(paths[5], QuotaRecord(now, 0, 0, "api_key") + "\n");
        Assert.True(source.Read(default)?.IsApi);
    }

    [Fact]
    public async Task CodexQuotaRetainedAcrossNewThreadStillAgesAndExpires()
    {
        using var files = new ServiceFiles();
        var initial = DateTimeOffset.UtcNow;
        var now = initial;
        var previous = files.FilePath("previous.jsonl");
        var newest = files.FilePath("newest.jsonl");
        File.WriteAllText(previous, QuotaRecord(now, 15, 25) + "\n");
        File.WriteAllText(newest, "{}\n");
        var db = files.Database("state.sqlite", "CREATE TABLE threads(id,rollout_path,recency_at_ms);" +
            $"INSERT INTO threads VALUES ('previous','{Sql(previous)}',1);");
        var service = new QuotaService("", null, () => now) { Codex = new(db, files.Root) };
        Assert.Equal(85, (await service.ReadAsync()).Accounts[1].FiveHourRemaining);
        var databaseWrite = File.GetLastWriteTimeUtc(db);
        var connection = files.Connection(db);
        try { ServiceFiles.Execute(connection, $"INSERT INTO threads VALUES ('newest','{Sql(newest)}',2);"); }
        finally { _ = ServiceFiles.Close(connection); }
        // An insert that fits an existing SQLite page can leave the fixture's file stamp unchanged.
        File.SetLastWriteTimeUtc(db, databaseWrite.AddSeconds(2));
        var rolloutWrite = File.GetLastWriteTimeUtc(previous);
        File.WriteAllText(previous, QuotaRecord(now, 55, 65) + "\n");
        File.SetLastWriteTimeUtc(previous, rolloutWrite.AddSeconds(2));
        now = initial.AddMinutes(31);
        var retained = (await service.ReadAsync()).Accounts[1];
        Assert.Equal(85, retained.FiveHourRemaining);
        Assert.True(retained.Stale);
        Assert.Equal(31, retained.AgeMinutes);
        now = initial.AddHours(1);
        Assert.Null((await service.ReadAsync()).Accounts[1].FiveHourRemaining);
        File.AppendAllText(newest, QuotaRecord(now, 7, 8) + "\n");
        Assert.Equal(93, (await service.ReadAsync()).Accounts[1].FiveHourRemaining);
    }

    private static string QuotaRecord(DateTimeOffset now, int five, int week, string plan = "pro") =>
        JsonSerializer.Serialize(new
        {
            type = "event_msg", timestamp = now, payload = new
            {
                type = "token_count",
                rate_limits = new { limit_id = "codex", plan_type = plan,
                    primary = new { window_minutes = 10080, used_percent = week, resets_at = now.AddHours(1).ToUnixTimeSeconds() },
                    secondary = new { window_minutes = 300, used_percent = five, resets_at = now.AddHours(1).ToUnixTimeSeconds() } }
            }
        });

    [Fact]
    public void SourceAndPackageTextContainNoMachineContent()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "build.ps1"))) root = root.Parent;
        Assert.NotNull(root);
        var source = new[] { "src", "tests", "scripts" }
            .SelectMany(dir => new DirectoryInfo(Path.Combine(root.FullName, dir)).EnumerateFiles("*", SearchOption.AllDirectories))
            .Where(file => !Path.GetRelativePath(root.FullName, file.FullName).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"));
        var loose = root.EnumerateFiles().Where(file => file.Name.StartsWith("README", StringComparison.OrdinalIgnoreCase)
            || file.Name is "SOURCE.md" or "build.ps1" or "NuGet.Config");
        var package = Environment.GetEnvironmentVariable("AIKEYPAD_TEXT_CHECK_OUTPUT");
        var published = package is null ? [] : new DirectoryInfo(package).EnumerateFiles("*", SearchOption.AllDirectories);
        var textExtensions = new[] { ".cs", ".csproj", ".xaml", ".ps1", ".psd1", ".cmd", ".bat", ".json", ".jsonl",
            ".xml", ".config", ".ini", ".toml", ".md", ".txt", ".props", ".targets", ".editorconfig", ".manifest", ".yml", ".yaml" };
        string[] projectNames = ["\u7535\u8111\u8c03\u6574", "\u6c42\u804c"];
        var username = Environment.UserName;
        var violations = new List<string>();
        foreach (var file in source.Concat(loose).Concat(published).Where(file => textExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase)))
        {
            var index = 0;
            foreach (var original in File.ReadLines(file.FullName))
            {
                index++;
                var line = Regex.Replace(original, @"[\\]+", "/");
                // Tests use an intentionally fictitious Example tree to exercise Windows absolute-path parsing.
                if (Path.GetRelativePath(root.FullName, file.FullName).StartsWith("tests" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    line = Regex.Replace(line, @"(?i)\bC:/Example(?=/|[^\w]|$)", "EXAMPLE");
                if (Regex.IsMatch(line, @"(?i)(?<![\w])([a-z]):/") || projectNames.Any(line.Contains)
                    || username.Length > 0 && Regex.IsMatch(line, @"(?<![\w])" + Regex.Escape(username) + @"(?![\w])", RegexOptions.IgnoreCase))
                    violations.Add(Path.GetRelativePath(root.FullName, file.FullName) + ":" + index);
            }
        }
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }
}
