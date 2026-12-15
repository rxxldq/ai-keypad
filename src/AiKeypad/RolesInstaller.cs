using System.Text;
using System.Text.Json;

namespace AiKeypad;

internal sealed record RolesInstallResult(int Applied, int Skipped, IReadOnlyList<string> Errors, bool NeedsNode)
{
    internal bool Succeeded => Errors.Count == 0 && Applied > 0;
    internal string Message => Errors.Count > 0 ? string.Join(" ", Errors.Distinct()) :
        Loc.Get(Succeeded ? "roles.installed" : "roles.noHost");
}

// Only the injected home and bundled tree are used. Existing installations are never replaced.
internal sealed class RolesInstaller(string home, string bundle, Func<bool> hasNode)
{
    private const string Config = "config.json";

    internal RolesInstallResult Apply(IReadOnlyCollection<TargetApp> apps, DivisionStartMode? mode, bool installMissing = true)
    {
        if (!Path.IsPathFullyQualified(home))
            return new(0, 0, [Loc.Get("roles.noHost")], false);
        var use = mode is not null ? AppChoice.Use(apps) : GuideUse.Ask;
        var selected = mode is null ? AppChoice.Choices : [.. apps];
        var targets = new List<(string Root, string Skill)>();
        if (selected.Contains(TargetApp.Claude)) targets.Add((".claude", PublicLinks.PolicyRepo));
        if (selected.Contains(TargetApp.Codex)) targets.Add((".codex", PublicLinks.PolicyRepo));
        if (selected.Contains(TargetApp.Nimbalyst) &&
            (mode is null || !selected.Contains(TargetApp.Claude) && !selected.Contains(TargetApp.Codex)))
            targets.Add((".claude", PublicLinks.PolicyNimbalystRepo));

        var (applied, skipped) = (0, 0);
        var errors = new List<string>();
        foreach (var (root, skill) in targets)
        {
            try
            {
                var host = Path.Combine(home, root);
                try { _ = File.GetAttributes(host); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { skipped++; continue; }
                host = SafeFiles.RequireLocalDirectory(host);
                var folder = Path.Combine(host, "skills");
                var destination = Path.Combine(folder, skill);
                EnsureRegularPath(destination);
                var start = DivisionStarts.Name(mode ?? DivisionStartMode.Manual);
                var provider = use == GuideUse.Ask ? null : use.ToString().ToLowerInvariant();
                if (Directory.Exists(destination)) Edit(destination, start, provider);
                else if (installMissing && mode is not null) Install(folder, skill, start, provider);
                else { skipped++; continue; }
                applied++;
            }
            catch (JsonException) { errors.Add(Loc.Format("roles.badConfig", root)); }
            catch (InvalidDataException) { errors.Add(Loc.Format("roles.badConfig", root)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { errors.Add(Loc.Format("roles.cannotWrite", root)); }
        }
        return new(applied, skipped, errors, mode is not null && applied > 0 && !hasNode());
    }

    private static void EnsureRegularPath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Redirected path.");
        }
    }

    private void Install(string folder, string skill, string start, string? use)
    {
        var source = Path.Combine(bundle, skill);
        EnsureRegularPath(source);
        Directory.CreateDirectory(folder);
        var stage = Path.Combine(folder, ".aikeypad-" + Guid.NewGuid().ToString("N"));
        try
        {
            Copy(source, stage);
            Edit(stage, start, use);
            EnsureRegularPath(folder);
            Directory.Move(stage, Path.Combine(folder, skill));
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var item in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Redirected bundle item.");
            var target = Path.Combine(destination, item.Name);
            if (item is DirectoryInfo) Copy(item.FullName, target);
            else File.Copy(item.FullName, target);
        }
    }

    private static void Edit(string directory, string start, string? use)
    {
        var path = Path.Combine(directory, Config);
        EnsureRegularPath(path);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) throw new UnauthorizedAccessException();
        var original = File.ReadAllBytes(path);
        var hasBom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var json = original.AsSpan(hasBom ? Encoding.UTF8.Preamble.Length : 0);
        using var parsed = JsonDocument.Parse(json.ToArray());
        var root = parsed.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("start", out _) && !root.TryGetProperty("providers", out _))
            throw new InvalidDataException();
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["start"] = start };
        if (use is not null) values["use"] = use;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var edits = new List<(int Start, int End, string Text)>();
        var reader = new Utf8JsonReader(json);
        var first = -1;
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName) continue;
            var property = reader.GetString()!;
            if (first < 0) first = (int)reader.TokenStartIndex;
            reader.Read();
            var begin = (int)reader.TokenStartIndex;
            reader.Skip();
            if (!values.TryGetValue(property, out var value)) continue;
            if (!seen.Add(property)) throw new InvalidDataException();
            edits.Add((begin, (int)reader.BytesConsumed, JsonSerializer.Serialize(value)));
        }
        var missing = values.Where(pair => !seen.Contains(pair.Key)).ToArray();
        if (missing.Length > 0)
        {
            var leading = Encoding.UTF8.GetString(json[..first]);
            var separator = leading[(leading.IndexOf('{') + 1)..];
            var colon = leading.Contains('\n') || separator.Length > 0 ? ": " : ":";
            var insert = string.Concat(missing.Select(pair =>
                JsonSerializer.Serialize(pair.Key) + colon + JsonSerializer.Serialize(pair.Value) + "," + separator));
            edits.Insert(0, (first, first, insert));
        }
        using var updated = new MemoryStream();
        if (hasBom) updated.Write(Encoding.UTF8.Preamble);
        var position = 0;
        foreach (var edit in edits)
        {
            updated.Write(json[position..edit.Start]);
            updated.Write(Encoding.UTF8.GetBytes(edit.Text));
            position = edit.End;
        }
        updated.Write(json[position..]);
        if (updated.GetBuffer().AsSpan(0, (int)updated.Length).SequenceEqual(original)) return;
        var temporary = Path.Combine(directory, ".aikeypad-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                updated.WriteTo(file);
            EnsureRegularPath(path);
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original)) throw new IOException("Config changed.");
            File.Replace(temporary, path, null);
        }
        finally { File.Delete(temporary); }
    }

    internal static bool NodeAvailable() => (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(directory => File.Exists(Path.Combine(directory.Trim('"'), "node.exe")));
}
