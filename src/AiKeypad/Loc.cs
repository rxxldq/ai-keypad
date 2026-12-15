using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AiKeypad;

public enum UiLanguage { System, Chinese, English }

// The one entry point for interface wording. Two embedded tables (strings-zh.json, strings-en.json) share one key set.
// A key missing from the active table falls back to the Chinese value; a key missing from both reads as empty text.
internal static class Loc
{
    private static readonly Dictionary<string, string> Zh = Read("strings-zh.json");
    private static readonly Dictionary<string, string> En = Read("strings-en.json");
    private static UiLanguage _choice = UiLanguage.System;
    private static volatile bool _chinese = ResolveChinese(UiLanguage.System, SystemCultureName());
    private static int _version;
    internal static event Action? Changed;
    internal static UiLanguage Choice => _choice;
    internal static bool IsChinese => _chinese;
    // Bumped whenever the displayed language changes; views fold it into their render caches.
    internal static int Version => Volatile.Read(ref _version);
    internal static CultureInfo Culture => _chinese ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo("en-US");
    internal static IReadOnlyDictionary<string, string> Table(bool chinese) => chinese ? Zh : En;

    internal static string StoredName(UiLanguage language) => language switch { UiLanguage.Chinese => "zh", UiLanguage.English => "en", _ => "system" };
    internal static UiLanguage ParseStored(string? value) => value?.Trim().ToLowerInvariant() switch
    { "zh" => UiLanguage.Chinese, "en" => UiLanguage.English, _ => UiLanguage.System };

    // The Windows display language (not the regional format): zh-* reads Chinese, everything else English.
    internal static bool ResolveChinese(UiLanguage choice, string systemCultureName) => choice switch
    {
        UiLanguage.Chinese => true,
        UiLanguage.English => false,
        _ => systemCultureName.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
             systemCultureName.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)
    };

    internal static string SystemCultureName()
    {
        try { return new CultureInfo(GetUserDefaultUILanguage()).Name; }
        catch (Exception e) when (e is CultureNotFoundException or DllNotFoundException or EntryPointNotFoundException)
        { return CultureInfo.CurrentUICulture.Name; }
    }
    [DllImport("kernel32.dll")] private static extern ushort GetUserDefaultUILanguage();

    internal static void Choose(UiLanguage choice) => Choose(choice, SystemCultureName());
    internal static void Choose(UiLanguage choice, string systemCultureName)
    {
        _choice = choice;
        var chinese = ResolveChinese(choice, systemCultureName);
        if (chinese == _chinese) return;
        _chinese = chinese; Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    internal static string Get(string key) => Lookup(_chinese ? Zh : En, Zh, key);
    // The active table first, then the Chinese value; a key in neither table reads as empty text, never as the key.
    internal static string Lookup(IReadOnlyDictionary<string, string> active, IReadOnlyDictionary<string, string> chinese, string key) =>
        active.TryGetValue(key, out var text) ? text : chinese.TryGetValue(key, out text) ? text : "";
    internal static bool Has(string key) => Zh.ContainsKey(key) || En.ContainsKey(key);
    internal static string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);
    // English tells one from many; Chinese has one form. Both tables carry both keys.
    internal static string Plural(string key, long count) =>
        string.Format(Culture, Get(key + (count == 1 && !_chinese ? ".one" : ".other")), count);

    private static Dictionary<string, string> Read(string name)
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream("AiKeypad." + name) ?? throw new InvalidDataException(name);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? throw new InvalidDataException(name);
    }
}
