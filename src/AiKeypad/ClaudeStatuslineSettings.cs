using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiKeypad;

internal enum StatuslineChange { Changed, Conflict, Unavailable, RecoveryMissing }
internal readonly record struct StatuslineMenu(bool Visible, bool Installed, bool Repair, bool RecoveryMissing = false);

internal sealed class ClaudeStatuslineSettings(string path, string stateDirectory)
{
    internal static ClaudeStatuslineSettings Default => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json"), AppPaths.Root);
    private string ActivePath => Path.Combine(stateDirectory, "claude-statusline-active.json");
    private string InvocationPath(Guid id) => Path.Combine(stateDirectory, $"claude-statusline-{id:N}.json");
    private sealed record Installation(Guid Id, string? OriginalToken, string? Inserted, string? Bash = null, string? Command = null);
    private sealed record Installed(Guid Id, string Command, string Executable, ClaudeStatuslineInvocation? Recovery);
    private sealed record ParsedCommand(Guid Id, string Executable, bool Bash, string? Original, bool Legacy);
    private static readonly object SettingsGate = new();
    private const string BashWord = """'(?:[^']|'"'"')*'""";
    private const string PowerShellWord = """'(?:[^']|'')*'""";
    private const string CallPattern = " --claude-statusline (?<id>[0-9a-f]{32})";
    private static readonly Regex BashCommand = new(
        @"\Aif \[ -f (?<exe>" + BashWord + @") \]; then \k<exe>" + CallPattern +
        """; else (?:exit 0|exec "\$BASH" -c (?<original>""" + BashWord + @")); fi\z");
    private static readonly Regex PowerShellCommand = new(
        @"\Aif \(\[System\.IO\.File\]::Exists\((?<exe>" + PowerShellWord + @")\)\) \{ & \k<exe>" + CallPattern +
        @"; exit \$LASTEXITCODE \}; (?:exit 0|& " + PowerShellWord +
        @" -NoProfile -NonInteractive -EncodedCommand (?<original>[A-Za-z0-9+/=]+); exit \$LASTEXITCODE)\z");
    private static readonly Regex LegacyCommand = new(
        @"\A(?:(?<ps>& )(?<exe>" + PowerShellWord + @")|(?<exe>" + BashWord + "))" + CallPattern + @"\z");
    private readonly record struct Member(int NameStart, int ValueStart, int End);
    internal Action? BeforeSettingsReplace { get; init; }
    internal Action? BeforeSettingsRollback { get; init; }
    internal Action? AfterSettingsReplace { get; init; }

    internal bool IsInstalled
    {
        get
        {
            lock (SettingsGate)
                try { return Reconcile(ReadSettings()) is not null; }
                catch (Exception e) when (WorkMonitorJson.Failure(e)) { return false; }
        }
    }

    internal StatuslineMenu Menu(string? executable, bool desktopVisible)
    {
        var canEnable = desktopVisible || SafeFiles.FinalDirectory(Path.GetDirectoryName(path)!) is not null;
        try
        {
            if (FindInstalled(ReadCommand(ReadSettings())) is not { } installed) return new(canEnable, false, false);
            var repair = executable is not null &&
                !string.Equals(installed.Executable.Replace('\\', '/'), executable.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
            return new(true, true, repair, installed.Recovery is null);
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return new(canEnable, false, false); }
    }

    internal ClaudeStatuslineInvocation? Invocation(Guid id)
    {
        var original = ReadInvocation(id);
        try
        {
            var installed = FindInstalled(ReadCommand(ReadSettings()));
            if (installed?.Id == id) return installed.Recovery is { } recovery ? recovery with { Active = true } : null;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
        return original is null ? null : original with { Active = false };
    }

    internal StatuslineChange Enable(string executable, string? bash)
    {
        lock (SettingsGate)
        try
        {
            var before = ReadSettings();
            if (Reconcile(before) is not null) return StatuslineChange.Conflict;
            var source = before ?? "{}"u8.ToArray();
            var members = Members(source, out var start);
            var id = Guid.NewGuid();
            string? original = null, originalToken = null, inserted = null;
            Member? replace = null;
            if (members.TryGetValue("statusLine", out var status))
            {
                var fields = Members(Value(source, status), out _, status.ValueStart);
                if (!fields.TryGetValue("type", out var type) || JsonSerializer.Deserialize<string>(Value(source, type)) != "command" ||
                    !fields.TryGetValue("command", out var existing)) return StatuslineChange.Conflict;
                original = JsonSerializer.Deserialize<string>(Value(source, existing));
                if (string.IsNullOrWhiteSpace(original) || original.Contains(ClaudeStatusline.Argument, StringComparison.OrdinalIgnoreCase))
                    return StatuslineChange.Conflict;
                originalToken = Encoding.UTF8.GetString(Value(source, existing));
                replace = existing;
            }
            var command = BuildCommand(executable, bash, id, original);
            byte[] after;
            if (replace is { } existingCommand)
                after = Splice(source, existingCommand.ValueStart, existingCommand.End, JsonSerializer.SerializeToUtf8Bytes(command));
            else
            {
                var spacing = members.Count == 0 ? "" : InitialIndent(source.AsSpan(start), members.Values.MinBy(m => m.NameStart).NameStart - start);
                var text = "\"statusLine\": " + JsonSerializer.Serialize(new { type = "command", command });
                inserted = spacing + text + (members.Count > 0 ? "," : "");
                after = Splice(source, start, start, Encoding.UTF8.GetBytes(inserted));
            }
            return Install(before, after, id, new(command, original, bash, OriginalToken: originalToken, Inserted: inserted, Executable: executable));
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return StatuslineChange.Unavailable; }
    }

    internal StatuslineChange Disable()
    {
        lock (SettingsGate)
        try
        {
            var before = ReadSettings();
            if (before is null || Reconcile(before) is not { } installed) return StatuslineChange.Conflict;
            if (installed.Recovery is not { } install) return StatuslineChange.RecoveryMissing;
            var fields = Members(before, out var opening);
            if (!fields.TryGetValue("statusLine", out var status)) return StatuslineChange.Conflict;
            byte[] after;
            if (install.OriginalToken is { } original)
            {
                var nested = Members(Value(before, status), out _, status.ValueStart);
                if (!nested.TryGetValue("command", out var command) ||
                    JsonSerializer.Deserialize<string>(Value(before, command)) != installed.Command) return StatuslineChange.Conflict;
                after = Splice(before, command.ValueStart, command.End, Encoding.UTF8.GetBytes(original));
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes(install.Inserted ?? "");
                if (bytes.Length == 0 || !before.AsSpan(opening).StartsWith(bytes) || status.End > opening + bytes.Length)
                {
                    if (Members(Value(before, status), out _).Count != 2) return StatuslineChange.Conflict;
                    after = RemoveMember(before, fields, status);
                }
                else
                {
                    var end = opening + bytes.Length;
                    var separator = bytes[^1] != ',' ? FollowingComma(before, end) : null;
                    after = RemoveRangeAndComma(before, opening, end, separator);
                }
            }
            _ = Members(after, out _);
            if (!ReplaceSettings(before, after)) return StatuslineChange.Conflict;
            File.Delete(ActivePath);
            try { AtomicWrite(Path.Combine(stateDirectory, ClaudeStatusline.QuotaFile), "{}"u8.ToArray()); }
            catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
            Cleanup();
            return StatuslineChange.Changed;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return StatuslineChange.Unavailable; }
    }

    internal StatuslineChange Repair(string executable)
    {
        lock (SettingsGate)
        try
        {
            var before = ReadSettings();
            if (before is null || Reconcile(before) is not { } installed) return StatuslineChange.Conflict;
            if (installed.Recovery is not { } restore) return StatuslineChange.RecoveryMissing;
            var id = Guid.NewGuid();
            var original = restore.OriginalCommand;
            var bash = restore.Bash;
            var command = BuildCommand(executable, bash, id, original);
            var status = Members(before, out _)["statusLine"];
            var member = Members(Value(before, status), out _, status.ValueStart)["command"];
            var after = Splice(before, member.ValueStart, member.End, JsonSerializer.SerializeToUtf8Bytes(command));
            var inserted = restore.Inserted;
            if (inserted is not null)
                inserted = inserted.Replace(JsonSerializer.Serialize(installed.Command), JsonSerializer.Serialize(command), StringComparison.Ordinal);
            return Install(before, after, id, new(command, original, bash, OriginalToken: restore.OriginalToken,
                Inserted: inserted, Executable: executable));
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return StatuslineChange.Unavailable; }
    }

    private StatuslineChange Install(byte[]? before, byte[] after, Guid id, ClaudeStatuslineInvocation invocation)
    {
        AtomicWrite(InvocationPath(id), JsonSerializer.SerializeToUtf8Bytes(invocation));
        AtomicWrite(ActivePath, JsonSerializer.SerializeToUtf8Bytes(new Installation(id, invocation.OriginalToken,
            invocation.Inserted, invocation.Bash, invocation.InstalledCommand)));
        var replaced = ReplaceSettings(before, after);
        if (!replaced) Reconcile(ReadSettings());
        Cleanup();
        return replaced ? StatuslineChange.Changed : StatuslineChange.Conflict;
    }

    private static string QuoteBash(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    private static string QuotePowerShell(string value) => "'" + value.Replace("'", "''") + "'";

    private static string BuildCommand(string executable, string? bash, Guid id, string? original)
    {
        var path = executable.Replace('\\', '/');
        var arguments = $"{ClaudeStatusline.Argument} {id:N}";
        if (bash is not null)
        {
            var quoted = QuoteBash(path);
            var fallback = original is null ? "exit 0" : $"exec \"$BASH\" -c {QuoteBash(original)}";
            return $"if [ -f {quoted} ]; then {quoted} {arguments}; else {fallback}; fi";
        }

        var exe = QuotePowerShell(path);
        var run = $"if ([System.IO.File]::Exists({exe})) {{ & {exe} {arguments}; exit $LASTEXITCODE }}; ";
        if (original is null) return run + "exit 0";
        var child = new ClaudeStatuslineInvocation("", original, null).Child()!;
        return run + $"& {QuotePowerShell(child.FileName)} {string.Join(' ', child.ArgumentList)}; exit $LASTEXITCODE";
    }

    private Installed? Reconcile(byte[]? before)
    {
        var command = ReadCommand(before);
        var installed = FindInstalled(command);
        if (installed is null && command?.Contains(ClaudeStatusline.Argument, StringComparison.OrdinalIgnoreCase) != true &&
            File.Exists(ActivePath)) File.Delete(ActivePath);
        return installed;
    }

    private Installed? FindInstalled(string? command)
    {
        if (command is null || ParseCommand(command) is not { } parsed) return null;
        var invocation = ReadInvocation(parsed.Id);
        if (invocation?.InstalledCommand == command)
            return new(parsed.Id, command, parsed.Executable, invocation);

        var active = ReadRecord<Installation>(ActivePath);
        ClaudeStatuslineInvocation? recovery = null;
        if (active?.Id == parsed.Id)
        {
            var recorded = active.Command ?? command;
            var activeCommand = recorded == command ? parsed : ParseCommand(recorded);
            if (activeCommand?.Id == parsed.Id) recovery = RecoverActive(active, activeCommand, recorded);
        }
        if (recovery?.InstalledCommand == command)
            return new(parsed.Id, command, parsed.Executable, recovery);

        if (parsed.Legacy || invocation is not null || recovery is not null ||
            !string.Equals(Path.GetFileName(parsed.Executable), "AiKeypad.exe", StringComparison.OrdinalIgnoreCase)) return null;
        var rebuilt = BuildCommand(parsed.Executable, parsed.Bash ? "" : null, parsed.Id, parsed.Original);
        return rebuilt == command ? new(parsed.Id, command, parsed.Executable, null) : null;
    }

    private static ParsedCommand? ParseCommand(string command)
    {
        try
        {
            var bash = BashCommand.Match(command);
            var match = bash.Success ? bash : PowerShellCommand.Match(command);
            var legacy = !match.Success;
            if (legacy) match = LegacyCommand.Match(command);
            if (!match.Success || !Guid.TryParseExact(match.Groups["id"].Value, "N", out var id)) return null;
            var useBash = bash.Success || legacy && !match.Groups["ps"].Success;
            var executable = Unquote(match.Groups["exe"].Value, useBash);
            if (!Path.IsPathFullyQualified(executable)) return null;
            var fallback = match.Groups["original"];
            var original = !fallback.Success ? null : useBash ? Unquote(fallback.Value, true) :
                Encoding.Unicode.GetString(Convert.FromBase64String(fallback.Value));
            return new(id, executable, useBash, original, legacy);
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return null; }
    }

    private static string Unquote(string word, bool bash) => bash
        ? word[1..^1].Replace("'\"'\"'", "'") : word[1..^1].Replace("''", "'");

    private ClaudeStatuslineInvocation? ReadInvocation(Guid id)
    {
        var record = ReadRecord<ClaudeStatuslineInvocation>(InvocationPath(id));
        if (record?.InstalledCommand is not { Length: > 0 } ||
            ParseCommand(record.InstalledCommand) is not { } parsed || parsed.Id != id) return null;
        try
        {
            var token = record.OriginalToken ?? (record.OriginalCommand is { } command ? JsonSerializer.Serialize(command) : null);
            if (!ValidRecovery(record.InstalledCommand, token, record.Inserted, out var original) ||
                original != record.OriginalCommand ||
                !parsed.Legacy && (parsed.Original != original || (record.Bash is not null) != parsed.Bash)) return null;
            return record with { OriginalToken = token };
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return null; }
    }

    private static ClaudeStatuslineInvocation? RecoverActive(Installation active, ParsedCommand parsed, string command)
    {
        try
        {
            if (active.OriginalToken is null && active.Inserted is null ||
                !ValidRecovery(command, active.OriginalToken, active.Inserted, out var original) ||
                (active.Bash is not null) != parsed.Bash || !parsed.Legacy && parsed.Original != original) return null;
            var expected = active.Command ?? (parsed.Legacy ?
                (parsed.Bash ? QuoteBash(parsed.Executable) : "& " + QuotePowerShell(parsed.Executable)) +
                    $" {ClaudeStatusline.Argument} {parsed.Id:N}" :
                BuildCommand(parsed.Executable, active.Bash, parsed.Id, original));
            return expected == command ? new(command, original, active.Bash, OriginalToken: active.OriginalToken,
                Inserted: active.Inserted, Executable: parsed.Executable) : null;
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return null; }
    }

    private static bool ValidRecovery(string command, string? token, string? inserted, out string? original)
    {
        original = token is null ? null : JsonSerializer.Deserialize<string>(token);
        if (token is not null && string.IsNullOrWhiteSpace(original)) return false;
        return inserted is null || token is null && ReadCommand(Encoding.UTF8.GetBytes("{" + inserted + "}")) == command;
    }

    private static string? ReadCommand(byte[]? settings)
    {
        if (settings is null || !Members(settings, out _).TryGetValue("statusLine", out var status)) return null;
        if (Value(settings, status)[0] != (byte)'{') return null;
        var fields = Members(Value(settings, status), out _, status.ValueStart);
        if (!fields.TryGetValue("type", out var type) || Value(settings, type)[0] != (byte)'"' ||
            JsonSerializer.Deserialize<string>(Value(settings, type)) != "command" ||
            !fields.TryGetValue("command", out var member) || Value(settings, member)[0] != (byte)'"') return null;
        return JsonSerializer.Deserialize<string>(Value(settings, member));
    }

    internal Task CleanupAfterStartupAsync() => Task.Run(Cleanup);

    private void Cleanup()
    {
        lock (SettingsGate)
        try
        {
            var command = ReadCommand(ReadSettings());
            var installed = FindInstalled(command);
            var directory = Path.GetDirectoryName(path)!;
            var prefix = Path.GetFileName(path) + ".aikeypad-";
            if (Directory.Exists(directory))
            {
                var backups = Directory.EnumerateFiles(directory, prefix + "*.bak")
                    .Where(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file)[prefix.Length..], "N", out _))
                    .OrderByDescending(File.GetLastWriteTimeUtc).Skip(3);
                foreach (var backup in backups) DeleteOwnFile(backup);
            }

            const string invocationPrefix = "claude-statusline-";
            if (!Directory.Exists(stateDirectory)) return;
            foreach (var invocation in Directory.EnumerateFiles(stateDirectory, invocationPrefix + "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(invocation)[invocationPrefix.Length..];
                if (Guid.TryParseExact(name, "N", out var id) && id != installed?.Id &&
                    command?.Contains(ClaudeStatusline.Argument + " " + name, StringComparison.OrdinalIgnoreCase) != true)
                    DeleteOwnFile(invocation);
            }
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
    }

    private static void DeleteOwnFile(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { }
    }

    private static byte[] RemoveMember(byte[] source, Dictionary<string, Member> fields, Member member)
    {
        var previous = fields.Values.Where(field => field.End < member.NameStart).DefaultIfEmpty().MaxBy(field => field.End);
        var separator = FollowingComma(source, member.End) ??
            (previous.End > 0 ? FollowingComma(source, previous.End) : null);
        return RemoveRangeAndComma(source, member.NameStart, member.End, separator);
    }

    // Start at a JSON value token's end. In a validated object only trivia can precede the separator.
    private static int? FollowingComma(ReadOnlySpan<byte> source, int start)
    {
        var index = start;
        while (index < source.Length)
        {
            if (source[index] == ',') return index;
            if (source[index] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') { index++; continue; }
            if (source[index..].StartsWith("//"u8))
            {
                var lineEnd = source[(index + 2)..].IndexOfAny((byte)'\r', (byte)'\n');
                if (lineEnd < 0) return null;
                index += lineEnd + 2;
            }
            else if (source[index..].StartsWith("/*"u8))
            {
                var commentEnd = source[(index + 2)..].IndexOf("*/"u8);
                if (commentEnd < 0) return null;
                index += commentEnd + 4;
            }
            else return null;
        }
        return null;
    }

    private static byte[] RemoveRangeAndComma(byte[] source, int start, int end, int? separator)
    {
        if (separator is not { } comma) return Splice(source, start, end, []);
        return comma < start
            ? Splice(source, comma, end, source.AsSpan(comma + 1, start - comma - 1))
            : Splice(source, start, comma + 1, source.AsSpan(end, comma - end));
    }

    private byte[]? ReadSettings()
    {
        try
        {
            using var file = SafeFiles.OpenLocal(path, ".json");
            if (file.Length > WorkMonitorJson.MaxBytes) throw new IOException();
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private bool ReplaceSettings(byte[]? before, byte[] after)
    {
        SafeFiles.RequireLocalWriteTarget(path);
        return LocalJsonFile.Replace(path, before, after, ReadSettings, retainBackup: true,
            BeforeSettingsReplace, BeforeSettingsRollback, AfterSettingsReplace);
    }

    internal static void AtomicWrite(string path, byte[] data, bool overwrite = true)
    {
        var temporary = WriteTemporary(path, data);
        try { File.Move(temporary, path, overwrite); }
        finally { File.Delete(temporary); }
    }

    private static string WriteTemporary(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(data);
            return temporary;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static T? ReadRecord<T>(string path) where T : class
    {
        try
        {
            using var json = WorkMonitorJson.Metadata(path);
            return json.Deserialize<T>();
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { return null; }
    }

    private static byte[] Splice(byte[] input, int start, int end, ReadOnlySpan<byte> replacement)
    {
        var result = new byte[input.Length - (end - start) + replacement.Length];
        input.AsSpan(0, start).CopyTo(result);
        replacement.CopyTo(result.AsSpan(start));
        input.AsSpan(end).CopyTo(result.AsSpan(start + replacement.Length));
        return result;
    }
    private static ReadOnlySpan<byte> Value(byte[] source, Member member) => source.AsSpan(member.ValueStart, member.End - member.ValueStart);
    private static string InitialIndent(ReadOnlySpan<byte> body, int firstName)
    {
        if (firstName <= 0) return "";
        var prefix = Encoding.UTF8.GetString(body[..firstName]);
        return prefix.All(char.IsWhiteSpace) ? prefix : "";
    }
    private static Dictionary<string, Member> Members(ReadOnlySpan<byte> source, out int opening, int offset = 0)
    {
        if (source.StartsWith("\uFEFF"u8)) { offset += 3; source = source[3..]; }
        var reader = new Utf8JsonReader(source, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        opening = checked(offset + (int)reader.BytesConsumed);
        var fields = new Dictionary<string, Member>();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var start = checked(offset + (int)reader.TokenStartIndex);
            var name = reader.GetString()!;
            if (!reader.Read()) throw new JsonException();
            var valueStart = checked(offset + (int)reader.TokenStartIndex);
            reader.Skip();
            if (!fields.TryAdd(name, new(start, valueStart, checked(offset + (int)reader.BytesConsumed)))) throw new JsonException();
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw new JsonException();
        return fields;
    }

    internal static string? FindGitBash()
    {
        var configured = Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH");
        if (File.Exists(configured)) return configured;
        var programFiles = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "Git", "bin", "bash.exe"));
        var fromPath = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(folder => Path.Combine(folder, "git.exe")).Where(File.Exists)
            .Select(git => Directory.GetParent(Path.GetDirectoryName(git)!)?.FullName)
            .OfType<string>().Select(root => Path.Combine(root, "bin", "bash.exe"));
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe");
        return programFiles.Append(local).Concat(fromPath).FirstOrDefault(File.Exists);
    }
}
