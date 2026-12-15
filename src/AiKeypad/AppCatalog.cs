using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiKeypad;

[Flags]
internal enum AppCapability
{
    None = 0, Conversations = 1, Quota = 2, Projects = 4, OpenLinks = 8,
    Direct = 16, Dispatch = 32, NewProject = 64
}

internal sealed record AppDefinition(TargetApp Id, string DisplayName)
{
    internal AppCapability Capabilities { get; init; }
    internal string? PackageFamily { get; init; }
    internal string? ImageContains { get; init; }
    internal string? ImageSuffix { get; init; }
    internal string? UninstallNamePrefix { get; init; }
    internal ImmutableArray<string> Paths { get; init; } = [];
    internal ImmutableDictionary<string, ImmutableArray<ushort>> Shortcuts { get; init; } =
        ImmutableDictionary<string, ImmutableArray<ushort>>.Empty;
    internal ImmutableArray<string> DocumentTitles { get; init; } = [];
    internal string? ExactPath { get; init; }
    internal bool Manual { get; init; }
    internal bool Hidden { get; init; }

    internal bool Has(AppCapability capability) => (Capabilities & capability) == capability;
    internal bool Supports(KeyAction key) => key switch
    {
        KeyAction.NewSession => Shortcuts.ContainsKey(key.JsonKey()),
        KeyAction.Approve or KeyAction.ApproveSession or KeyAction.ApproveAlways or KeyAction.Reject =>
            !Manual && DocumentTitles.Length != 0,
        _ => false
    };
}

internal static class AppCatalog
{
    private sealed record CatalogData(AppData[] Applications,
        Dictionary<string, string[]> ManualBlockedPrograms);
    private sealed record AppData(string Id, string DisplayName, string? PackageFamily, string? ImageContains,
        string? ImageSuffix, string? UninstallNamePrefix, ImmutableArray<string> Paths, AppCapability Capabilities,
        ImmutableDictionary<string, ImmutableArray<ushort>>? Shortcuts, ImmutableArray<string> DocumentTitles);
    private static readonly CatalogData Data = ReadData();
    private static readonly ImmutableArray<AppDefinition> Descriptions = Data.Applications.Select(row => new AppDefinition(new(row.Id), row.DisplayName)
    {
        PackageFamily = row.PackageFamily, ImageContains = row.ImageContains, ImageSuffix = row.ImageSuffix,
        UninstallNamePrefix = row.UninstallNamePrefix, Paths = row.Paths.IsDefault ? [] : row.Paths,
        Capabilities = row.Capabilities, Shortcuts = row.Shortcuts ?? ImmutableDictionary<string, ImmutableArray<ushort>>.Empty,
        DocumentTitles = row.DocumentTitles.IsDefault ? [] : row.DocumentTitles
    }).ToImmutableArray();
    internal static IReadOnlyList<AppDefinition> BuiltIns => Descriptions;
    private static string OverrideNotice => Loc.Get("apps.overrideInvalid");

    private static CatalogData ReadData()
    {
        using var stream = Resource("apps.json");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter<AppCapability>());
        return JsonSerializer.Deserialize<CatalogData>(stream, options) ?? throw new InvalidDataException();
    }

    internal static Stream Resource(string name) =>
        typeof(AppCatalog).Assembly.GetManifestResourceStream("AiKeypad." + name) ?? throw new InvalidDataException(name);

    internal static AppDefinition? BuiltIn(TargetApp app) => Descriptions.FirstOrDefault(a => a.Id == app);

    internal static IReadOnlyList<AppDefinition> LoadOverrides(string path, out string? notice)
    {
        notice = null;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 256 * 1024) throw new JsonException();
            using var reader = new StreamReader(stream);
            return WithOverrides(reader.ReadToEnd(), out notice);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return BuiltIns; }
        catch (Exception e) when (WorkMonitorJson.Failure(e)) { notice = OverrideNotice; return BuiltIns; }
    }

    internal static IReadOnlyList<AppDefinition> WithOverrides(string json, out string? notice)
    {
        notice = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var values = Fields(doc.RootElement, "applications");
            var apps = Descriptions.ToList();
            var ids = new HashSet<TargetApp>();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in values["applications"].EnumerateArray())
            {
                var fields = Fields(row, "id", "displayName", "hidden", "path");
                var id = RequiredText(fields["id"]);
                if (id.Length > 64 || id.StartsWith("manual-", StringComparison.OrdinalIgnoreCase) ||
                    !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')) throw new JsonException();
                var app = new TargetApp(id);
                if (!ids.Add(app)) throw new JsonException();
                var index = apps.FindIndex(a => a.Id == app);
                var displayName = fields.TryGetValue("displayName", out var display) ? RequiredText(display) : null;
                var hidden = fields.TryGetValue("hidden", out var hide) && hide.GetBoolean();
                if (index >= 0)
                {
                    if (fields.ContainsKey("path")) throw new JsonException();
                    var existing = apps[index];
                    apps[index] = existing with { Hidden = hidden, DisplayName = displayName ?? existing.DisplayName };
                    continue;
                }
                var path = RequiredText(fields["path"], 32767);
                if (ManualRefusal(path) is not null) throw new JsonException();
                path = Path.GetFullPath(path);
                if (AppDetector.Windows.Identify(BuiltIns, path) is not null || !paths.Add(path)) throw new JsonException();
                apps.Add(new(app, displayName ?? Path.GetFileNameWithoutExtension(path)) { ExactPath = path, Hidden = hidden });
            }
            return apps.ToImmutableArray();
        }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is KeyNotFoundException)
        { notice = OverrideNotice; return BuiltIns; }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement row, params string[] allowed)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in row.EnumerateObject())
            if (!allowed.Contains(field.Name, StringComparer.Ordinal) || !fields.TryAdd(field.Name, field.Value))
                throw new JsonException();
        return fields;
    }

    private static string RequiredText(JsonElement value, int max = 128)
    {
        var text = value.GetString()?.Trim();
        return text is not null && text.Length > 0 && text.Length <= max && !text.Any(char.IsControl)
            ? text : throw new JsonException();
    }

    internal static AppDefinition? Identify(IEnumerable<AppDefinition> apps, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        // Built-in image rules take precedence even when the corresponding entry is hidden.
        return apps.FirstOrDefault(app => app.ImageSuffix is { } suffix &&
            path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
            (app.ImageContains is null || path.Contains(app.ImageContains, StringComparison.OrdinalIgnoreCase))) ??
            apps.FirstOrDefault(app => app.ExactPath is { } exact && exact.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    internal static string? ManualRefusal(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !SafeFiles.IsLocalAbsolute(path) ||
            path.AsSpan(2).Contains(':') || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return Loc.Get("refuse.path");
        try { path = Path.GetFullPath(path); }
        catch (Exception e) when (WorkMonitorJson.Failure(e) || e is NotSupportedException)
        { return Loc.Get("refuse.path"); }
        var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows, Environment.SpecialFolderOption.DoNotVerify);
        if (!string.IsNullOrEmpty(system) && path.StartsWith(Path.TrimEndingDirectorySeparator(system) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)) return Loc.Get("refuse.system");
        if (string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return Loc.Get("refuse.keypad");
        var file = Path.GetFileName(path);
        foreach (var pair in Data.ManualBlockedPrograms)
            if (pair.Value.Contains(file, StringComparer.OrdinalIgnoreCase)) return Loc.Get("refuse." + pair.Key);
        return null;
    }

    internal static AppDefinition? CreateManual(string path)
    {
        if (ManualRefusal(path) is not null) return null;
        path = Path.GetFullPath(path);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        return new(new("manual-" + hash), Path.GetFileNameWithoutExtension(path)) { ExactPath = path, Manual = true };
    }

    internal static IReadOnlyList<AppDefinition> WithManual(IReadOnlyList<AppDefinition> catalog, IEnumerable<string> paths)
    {
        var apps = catalog.ToList();
        foreach (var path in paths)
            if (CreateManual(path) is { } app && AppDetector.Windows.Identify(apps, app.ExactPath) is null) apps.Add(app);
        return apps.ToImmutableArray();
    }
}

internal sealed class AppAvailability
{
    private AppDefinition[] _visible = [];
    internal IReadOnlyList<AppDefinition> Installed { get; private set; } = [];
    internal IReadOnlyList<AppDefinition> Visible => Volatile.Read(ref _visible);
    internal event Action? Changed;
    internal AppDefinition? Find(TargetApp app) => Visible.FirstOrDefault(a => a.Id == app);
    internal bool Has(TargetApp app, AppCapability capability) => Find(app)?.Has(capability) == true;
    internal bool ApplyDetected(IReadOnlyList<AppDefinition>? detected, PanelSettings settings)
    {
        if (detected is not null) Installed = detected;
        var next = Installed.Where(a => settings.AppVisibility.TryGetValue(a.Id.Id, out var visible) ? visible : !a.Hidden).ToArray();
        if (Visible.SequenceEqual(next)) return false;
        Volatile.Write(ref _visible, next);
        Changed?.Invoke();
        return true;
    }
}
