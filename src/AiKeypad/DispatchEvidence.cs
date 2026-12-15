using System.Text;
using System.Text.RegularExpressions;

namespace AiKeypad;

// Only a dispatch projection survives parsing. Shell text is data and is never executed.
internal sealed record DispatchEvidence(string Call, DateTimeOffset Time, string ThreadId, string Cwd, string Model, string TaskId, string What)
{
    // Byte offset of the transcript record that holds the call. The heading (What) is never stored; it is read again from the card.
    public long Offset { get; init; } = -1;
    // From the route card the call named: the project it routes for and its phase. Together with TaskId they say whose route this is.
    public string Project { get; init; } = "";
    public string Phase { get; init; } = "";
}
internal static class DispatchReader
{
    private const string Statement = @"(?:^|[;&|])\s*(?:&\s*)?";
    private const string Prefix = """(?:(?:"[^"]*[/\\]|'[^']*[/\\]|[^\s"';|&]*[/\\])?)""";
    private static readonly Regex Exec = new(Statement + Prefix + """["']?codex(?:\.exe)?["']?\s+exec\b""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Route = new(Statement + """node(?:\.exe)?\s+""" + Prefix + """["']?route-task\.cjs["']?(?=\s)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex HereDoc = new("""(?<!<)<<(?<tabs>-)?[ \t]*["']?(?<end>[A-Za-z_][A-Za-z_0-9]*)["']?\s*(?:#.*)?$""", RegexOptions.CultureInvariant);
    private static readonly Regex CardReferences = new("""(?:"([^"\r\n]+\.md)"|'([^'\r\n]+\.md)'|[^\s"'<>（）()`]+\.md)(?=$|[\s"'<>（）()`，。；,;:])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Summary(string text, string cwd)
    {
        var heading = Heading(text, cwd);
        return heading.Length > 0 ? heading : WorkDivision.OneLine(text, 40);
    }

    internal static string TaskId(string text, string cwd)
    {
        var match = Regex.Match(text, @"(?:taskId[\""':=\s]+|任务\s+)([a-zA-Z0-9][\w-]+)", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string Heading(string text, string cwd)
    {
        foreach (Match match in CardReferences.Matches(text))
        {
            // A reference glued to a verb ("只执行docs/x.md") still names the card; drop the leading prose.
            var value = match.Value.Trim('"', '\'');
            var heading = CardHeading(value, cwd);
            if (heading.Length == 0) heading = CardHeading(Regex.Replace(value, @"^[\u2E80-\uFFFF]+", ""), cwd);
            if (heading.Length > 0) return heading;
        }
        return "";
    }

    private static string CardHeading(string value, string cwd)
    {
        try
        {
            using var file = BoundedOpen(value, cwd, ".md");
            if (file is null || file.Length > 128 * 1024) return "";
            using var reader = new StreamReader(file, Encoding.UTF8);
            var heading = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal));
            return heading is null ? "" : WorkDivision.OneLine(Regex.Replace(heading[2..], @"^任务卡\s*\d+\s*[:：]\s*", ""), 40);
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException) { return ""; }
    }

    private static string MsysPath(string path) => path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == '/'
        ? path[1] + ":" + path[2..] : path;

    // Record-supplied names are screened first; the file itself is then opened only through SafeFiles (local, inside the final root).
    private static FileStream? BoundedOpen(string value, string cwd, string extension)
    {
        if (string.IsNullOrWhiteSpace(value) || !SafeFiles.IsLocalAbsolute(cwd)) return null;
        value = MsysPath(value);
        if (Path.IsPathRooted(value) && !SafeFiles.IsLocalAbsolute(value)) return null;
        var root = Path.GetFullPath(cwd);
        var path = Path.GetFullPath(value, root);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("..\\", StringComparison.Ordinal)) return null;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            if (part.StartsWith('.') || part.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || part.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || part.Equals("auth.json", StringComparison.OrdinalIgnoreCase)
                || part.Equals("tokens.json", StringComparison.OrdinalIgnoreCase)) return null;
        return SafeFiles.OpenUnder(root, path, extension);
    }

    // Skip heredoc and PowerShell here-string bodies before looking for a command.
    private static IEnumerable<string> Statements(string command)
    {
        using var lines = new StringReader(command);
        string? end = null;
        var stripTabs = false;
        var continued = new StringBuilder();
        while (lines.ReadLine() is { } line)
        {
            if (end is not null)
            {
                if ((stripTabs ? line.TrimStart('\t') : line) == end) end = null;
                continue;
            }
            var here = HereDoc.Match(line);
            if (here.Success)
            {
                end = here.Groups["end"].Value;
                stripTabs = here.Groups["tabs"].Success;
            }
            else if (line.TrimEnd().EndsWith("@'", StringComparison.Ordinal)) end = "'@";
            else if (line.TrimEnd().EndsWith("@\"", StringComparison.Ordinal)) end = "\"@";
            if (line.EndsWith('\\') || line.EndsWith('`'))
            {
                continued.Append(line.AsSpan(0, line.Length - 1));
                continue;
            }
            if (continued.Length > 0)
            {
                continued.Append(line);
                line = continued.ToString();
                continued.Clear();
            }
            yield return line;
        }
    }

    private static readonly Regex ShellAssignment = new("""(?:^|[;&|]\s*)(?:export\s+|local\s+)?(?<name>[A-Za-z_][A-Za-z0-9_]*)=(?<value>"[^"$`\r\n]*"|'[^'\r\n]*'|[^\s"'$`();&|<>]+)(?=\s|;|&|\||$)""", RegexOptions.CultureInvariant);
    private static readonly Regex PowerShellAssignment = new("""^\s*\$(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?<value>"[^"$`\r\n]*"|'[^'\r\n]*')\s*$""", RegexOptions.CultureInvariant);

    // Only literal assignments seen earlier in the same command are expanded; nothing is evaluated.
    private static IEnumerable<string> Expanded(IEnumerable<string> lines)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            foreach (Match match in ShellAssignment.Matches(line)) variables[match.Groups["name"].Value] = match.Groups["value"].Value.Trim('"', '\'');
            if (PowerShellAssignment.Match(line) is { Success: true } ps) variables[ps.Groups["name"].Value] = ps.Groups["value"].Value.Trim('"', '\'');
            var text = line;
            foreach (var variable in variables)
                text = Regex.Replace(text, @"\$\{" + Regex.Escape(variable.Key) + @"\}|\$" + Regex.Escape(variable.Key) + @"(?![A-Za-z0-9_])", variable.Value.Replace("$", "$$"), RegexOptions.CultureInvariant);
            yield return text;
        }
    }

    private sealed record CommandArgs(List<string> Words, string Stdin);

    private static CommandArgs Arguments(string tail)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var quote = '\0';
        var readingStdin = false;
        var readingOutput = false;
        var hasWord = false;
        var stdin = "";
        void FinishWord()
        {
            if (!hasWord) return;
            if (readingStdin) stdin = word.ToString();
            else if (!readingOutput) words.Add(word.ToString());
            word.Clear();
            readingStdin = readingOutput = hasWord = false;
        }
        for (var i = 0; i < tail.Length; i++)
        {
            var c = tail[i];
            if (quote == '\0')
            {
                if (c is '\'' or '"') { quote = c; hasWord = true; continue; }
                if (char.IsWhiteSpace(c)) { FinishWord(); continue; }
                if (c is ';' or '|' or '&') break;
                if (c is '<' or '>')
                {
                    FinishWord();
                    if (i + 1 < tail.Length && tail[i + 1] == c) i++;
                    readingStdin = c == '<';
                    readingOutput = c == '>';
                    continue;
                }
                if (c == '#' && !hasWord) break;
            }
            else if (quote == c) { quote = '\0'; continue; }
            if ((c == '\\' && quote != '\'') || (c == '`' && quote != '\''))
            {
                // Keep Windows path separators and handle escaped quotes and shell metacharacters.
                if (i + 1 < tail.Length && (tail[i + 1] == quote && quote != '\0'
                    || quote == '\0' && tail[i + 1] is ' ' or '\'' or '"' or '&' or ';' or '|' or '<' or '>'))
                    c = tail[++i];
            }
            word.Append(c);
            hasWord = true;
        }
        if (quote == '\0') FinishWord();
        return new(words, stdin);
    }

    internal static DispatchEvidence? Parse(string command, string cwd, string call, DateTimeOffset time)
    {
        if (time == DateTimeOffset.MinValue) return null;
        CommandArgs? exec = null;
        var routeCard = "";
        foreach (var line in Expanded(Statements(command)))
        {
            if (exec is null && Exec.Match(line) is { Success: true } codex)
                exec = Arguments(line[(codex.Index + codex.Length)..]);
            if (routeCard.Length == 0 && Route.Match(line) is { Success: true } route)
                routeCard = Arguments(line[(route.Index + route.Length)..]).Words.FirstOrDefault() ?? "";
            if (exec is not null && routeCard.Length > 0) break;
        }
        string Option(string name)
        {
            var index = exec?.Words.IndexOf(name) ?? -1;
            return index >= 0 && index + 1 < exec!.Words.Count ? exec.Words[index + 1] : "";
        }
        var directory = MsysPath(Option("-C"));
        try
        {
            cwd = MsysPath(cwd);
            if (directory.Length > 0)
                cwd = Path.IsPathFullyQualified(directory) ? Path.GetFullPath(directory) : Path.GetFullPath(directory, cwd);
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException) { return null; }

        var task = ""; var project = ""; var phase = "";
        var what = "";
        try
        {
            using (var route = BoundedOpen(routeCard, cwd, ".json"))
                if (route is not null)
                {
                    using var json = WorkMonitorJson.Metadata(route);
                    task = WorkMonitorJson.S(json.RootElement, "taskId");
                    project = WorkMonitorJson.S(json.RootElement, "projectRoot"); phase = WorkMonitorJson.S(json.RootElement, "phaseId");
                }
            if (exec is not null)
            {
                what = exec.Words.Where(w => w.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    .Select(w => CardHeading(w, cwd)).FirstOrDefault(h => h.Length > 0) ?? "";
                if (what.Length == 0)
                {
                    using var file = BoundedOpen(exec.Stdin, cwd, ".txt");
                    if (file is not null)
                    {
                        Span<byte> buffer = stackalloc byte[4096];
                        var bytes = file.ReadAtLeast(buffer, buffer.Length, false);
                        what = Heading(Encoding.UTF8.GetString(buffer[..bytes]), cwd);
                    }
                }
            }
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException) { }
        if (exec is null && task.Length == 0) return null;
        var resume = Option("resume");
        return new(call, time, Guid.TryParse(resume, out var id) ? id.ToString("D") : "", cwd, Option("-m"), task, what) { Project = project, Phase = phase };
    }
}

