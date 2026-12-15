using System.Windows;
using System.Windows.Media;

namespace AiKeypad;

internal sealed record ThemePalette(string Id, string GlassTop, string GlassBottom, string Text, string Secondary,
    string Accent, string AccentTop, string AccentBottom, string Selection, string Line, string Inset, string Error,
    string WaitTop, string WaitBottom, string WaitText)
{
    internal string Name => Loc.Get("theme." + Id);
}
internal static class Theme
{
    internal static readonly ThemePalette[] Palettes = [
        new("green", "#eaf3ed", "#f4f9f6", "#1f2c26", "#48554e", "#2e6748", "#397e59", "#2e6748", "#dcebe2", "#d3e2d9", "#b5cabd", "#a52c32", "#386e5f", "#2e6d4d", "#ffffff"),
        new("blue", "#e9f0f6", "#f4f8fb", "#1f2c26", "#48554e", "#305e81", "#3975a2", "#305e81", "#dae7f1", "#d2dfe9", "#b4c6d4", "#a52c32", "#346b95", "#315f85", "#ffffff"),
        new("pink", "#f7ecee", "#fcf6f7", "#1f2c26", "#48554e", "#883f55", "#a45069", "#883f55", "#f3e0e5", "#ebd9de", "#d6bdc4", "#a52c32", "#923e57", "#873d55", "#ffffff"),
        new("graphite", "#3d4347", "#212528", "#f2f7f3", "#c5cdd0", "#c9e0f0", "#4e565b", "#282e32", "#464e52", "#565e63", "#192024", "#ff9d94", "#ffffff", "#eceff0", "#171c1f")
    ];
    [ThreadStatic] private static ResourceDictionary? _resources;
    [ThreadStatic] private static ThemePalette? _current;
    internal static ResourceDictionary Resources { get { if (_resources is null) { _resources = new(); Apply("green"); } return _resources; } }
    internal static ThemePalette Current { get => _current ?? Palettes[0]; private set => _current = value; }
    internal static event Action? Changed;
    internal static string Normalize(string? id) => Palettes.Any(p => p.Id == id) ? id! : "green";
    internal static Color Color(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    internal static SolidColorBrush Brush(string hex) { var b = new SolidColorBrush(Color(hex)); b.Freeze(); return b; }
    private static LinearGradientBrush Gradient(string top, string bottom) { var b = new LinearGradientBrush(Color(top), Color(bottom), 90); b.Freeze(); return b; }
    internal static void Apply(string id)
    {
        _resources ??= new();
        Current = Palettes.Single(p => p.Id == Normalize(id)); var p = Current;
        Resources["UiFont"] = new FontFamily("Source Han Sans CN, Microsoft YaHei UI");
        Resources["NumberFont"] = new FontFamily("Bahnschrift, Segoe UI");
        if (!Resources.Contains(typeof(System.Windows.Controls.Primitives.ScrollBar))) Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/AiKeypad;component/ThinScroll.xaml", UriKind.Relative) });
        Resources["Shell"] = Gradient("#ffffff", p.Id == "blue" ? "#edf1f5" : p.Id == "pink" ? "#f5eff0" : "#edf3ef");
        Resources["Glass"] = Gradient(p.GlassTop, p.GlassBottom);
        Resources["Text"] = Brush(p.Text); Resources["Secondary"] = Brush(p.Secondary);
        Resources["Ink"] = Brush("#17211c"); Resources["InkSecondary"] = Brush("#5a6761");
        Resources["KeySecondary"] = p.Id == "graphite" ? Resources["InkSecondary"] : Resources["Secondary"];
        Resources["AccentOnWhite"] = Brush(p.Id == "graphite" ? "#3c6279" : p.Accent);
        Resources["Accent"] = Brush(p.Accent); Resources["Primary"] = Gradient(p.AccentTop, p.AccentBottom);
        Resources["GuideSelectedOutline"] = p.Id == "graphite" ? Resources["Accent"] : Resources["Primary"];
        Resources["PrimaryText"] = Brush("#ffffff"); Resources["Wait"] = Gradient(p.WaitTop, p.WaitBottom); Resources["WaitText"] = Brush(p.WaitText);
        Resources["Selection"] = Brush(p.Selection); Resources["Line"] = Brush(p.Line); Resources["Inset"] = Brush(p.Inset);
        Resources["RolesInk"] = p.Id == "graphite" ? Resources["Text"] : Resources["Ink"];
        Resources["RolesKey"] = Brush(p.Id == "graphite" ? p.GlassBottom : p.Id == "pink" ? "#fbf6f7" : p.Id == "blue" ? "#f3f7fa" : "#f3f8f5");
        Resources["Key"] = Gradient("#ffffff", p.Id == "pink" ? "#fbf6f7" : p.Id == "blue" ? "#f3f7fa" : "#f3f8f5");
        Resources["GlassFlat"] = Resources["Glass"];
        Resources["AskRed"] = Brush("#b42335");
        Resources["ScreenDisabled"] = Brush(p.Id == "graphite" ? "#a7b1b5" : "#65736d");
        Resources["ScrollThumb"] = Brush(p.Id == "graphite" ? "#8b989e" : p.Inset);
        Resources["Slot"] = Brush(p.Id == "graphite" ? "#dbe0e2" : p.Selection);
        Resources["TitleHover"] = Resources["Slot"];
        Resources["Error"] = Brush(p.Error); Resources["WarningInk"] = Brush("#8f4a3c"); Resources["Disabled"] = Brush("#69776f");
        Resources["Shadow"] = Brush("#203a2b");
        Resources["Highlight"] = Brush("#ffffff"); Resources["Edge"] = Brush("#b5c4bc");
        Changed?.Invoke();
    }
    internal static void Attach(FrameworkElement element)
    {
        element.Resources.MergedDictionaries.Add(Resources);
        element.SetResourceReference(System.Windows.Controls.Control.FontFamilyProperty, "UiFont");
        Resources["UiFont"] = new FontFamily("Source Han Sans CN, Microsoft YaHei UI");
        Resources["NumberFont"] = new FontFamily("Bahnschrift, Segoe UI");
    }
    internal static double Contrast(string foreground, string background)
    {
        static double L(Color c) { static double F(byte b) { var n = b / 255d; return n <= .04045 ? n / 12.92 : Math.Pow((n + .055) / 1.055, 2.4); } return .2126 * F(c.R) + .7152 * F(c.G) + .0722 * F(c.B); }
        var a = L(Color(foreground)); var b = L(Color(background)); return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }
}
