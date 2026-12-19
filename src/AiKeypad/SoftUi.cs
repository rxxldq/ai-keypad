using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Text.RegularExpressions;

namespace AiKeypad;

internal static class UiText
{
    // One presentation boundary, including tooltips/automation. The editable folder box is exempt.
    internal static string Safe(string? text) => Regex.Replace(text ?? "", @"(?:\\\\\?\\)?[A-Za-z]:[\\/][^\s，。；「」\""<>]*|\\\\[^\s，。；「」\""<>]+", "…");
}
internal static class Motion
{
    internal const int SwapOutMs = 80, SwapInMs = 140;
    internal static bool? Override { get; set; }
    internal static bool Enabled => Override ?? SystemParameters.ClientAreaAnimation;
    internal static void Fade(UIElement e, int milliseconds = 140)
    { e.BeginAnimation(UIElement.OpacityProperty, Enabled ? new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(milliseconds)) : null); e.Opacity = 1; }
    internal static void Slide(FrameworkElement e, double from, int ms)
    {
        var transform = new TranslateTransform(); e.RenderTransform = transform;
        if (Enabled) transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }
    internal static void CrossFade(Grid host, Action change, int milliseconds)
    {
        if (!Enabled || !host.IsVisible || host.ActualWidth < 1 || host.ActualHeight < 1) { change(); return; }
        var dpi = VisualTreeHelper.GetDpi(host);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(host.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(host); bitmap.Freeze();
        var overlay = new Image { Source = bitmap, Stretch = Stretch.None, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        change(); host.Children.Add(overlay);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(milliseconds)); fade.Completed += (_, _) => host.Children.Remove(overlay); overlay.BeginAnimation(UIElement.OpacityProperty, fade);
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object> Swaps = new();
    // Replaces content in two beats and never draws two copies: the old body fades out where it stands, the
    // change (new size, new content) happens while it is invisible, then the new body fades in.
    internal static void FadeSwap(UIElement body, Action change, int outMilliseconds = SwapOutMs, int inMilliseconds = SwapInMs)
    {
        if (!Enabled || !body.IsVisible) { body.BeginAnimation(UIElement.OpacityProperty, null); body.Opacity = 1; change(); return; }
        var token = new object(); Swaps.Remove(body); Swaps.Add(body, token);
        var fadeOut = new DoubleAnimation(body.Opacity, 0, TimeSpan.FromMilliseconds(outMilliseconds)) { FillBehavior = FillBehavior.HoldEnd };
        fadeOut.Completed += (_, _) =>
        {
            if (!Swaps.TryGetValue(body, out var current) || !ReferenceEquals(current, token)) return;
            body.BeginAnimation(UIElement.OpacityProperty, null); body.Opacity = 0;
            change();
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(inMilliseconds));
            body.BeginAnimation(UIElement.OpacityProperty, fadeIn); body.Opacity = 1;
        };
        body.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }
    internal static void ChangeTheme(string id)
    {
        var hosts = Application.Current?.Windows.OfType<Window>().Where(w => w.IsVisible && w.WindowState != WindowState.Minimized)
            .Select(w => w.Content).OfType<Grid>().ToArray() ?? [];
        void Apply(int index) { if (index == hosts.Length) Theme.Apply(id); else CrossFade(hosts[index], () => Apply(index + 1), 160); }
        Apply(0);
    }
}
internal sealed class SoftButton : Button
{
    internal static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(nameof(CornerRadius),
        typeof(CornerRadius), typeof(SoftButton), new PropertyMetadata(new CornerRadius(14)));
    internal CornerRadius CornerRadius { get => (CornerRadius)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }
    private string _foregroundKey = "Ink";
    internal string ForegroundKey { set { _foregroundKey = value; SetResourceReference(ForegroundProperty, IsEnabled ? value : "Disabled"); } }
    internal SoftButton()
    {
        Focusable = false; Cursor = Cursors.Hand; BorderThickness = new(0); Padding = new(0);
        HorizontalContentAlignment = HorizontalAlignment.Center; VerticalContentAlignment = VerticalAlignment.Center;
        SetResourceReference(BackgroundProperty, "Key"); SetResourceReference(ForegroundProperty, "Ink");
        static System.Windows.Data.Binding FromButton(string property) => new(property) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent };
        var cap = new FrameworkElementFactory(typeof(KeyCapBorder)); cap.Name = "Cap";
        cap.SetBinding(Border.CornerRadiusProperty, FromButton(nameof(CornerRadius)));
        cap.SetBinding(Border.BackgroundProperty, FromButton(nameof(Background)));
        cap.SetBinding(Border.PaddingProperty, FromButton(nameof(Padding)));
        cap.SetResourceReference(Border.BorderBrushProperty, "Edge"); cap.SetValue(Border.BorderThicknessProperty, new Thickness(.7, .7, .7, 2));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetBinding(HorizontalAlignmentProperty, FromButton(nameof(HorizontalContentAlignment)));
        content.SetBinding(VerticalAlignmentProperty, FromButton(nameof(VerticalContentAlignment)));
        cap.AppendChild(content); var template = new ControlTemplate(typeof(Button)) { VisualTree = cap };
        var flat = new Trigger { Property = BackgroundProperty, Value = null }; flat.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0), "Cap")); template.Triggers.Add(flat); Template = template;
        RenderTransform = new TranslateTransform();
        PreviewMouseLeftButtonDown += (_, _) => Press(1.5, 60);
        PreviewMouseLeftButtonUp += (_, _) => Press(0, 120);
        MouseLeave += (_, _) => { Press(0, 120); Hover(false); };
        MouseEnter += (_, _) => { if (IsEnabled) Hover(true); };
        IsEnabledChanged += (_, _) => { SetResourceReference(ForegroundProperty, IsEnabled ? _foregroundKey : "Disabled"); };
    }
    private void Press(double y, int ms) { var t = (TranslateTransform)RenderTransform; t.BeginAnimation(TranslateTransform.YProperty, Motion.Enabled ? new DoubleAnimation(y, TimeSpan.FromMilliseconds(ms)) : null); t.Y = y; }
    private void Hover(bool on)
    {
        if (GetTemplateChild("Cap") is not KeyCapBorder cap) return;
        var value = on ? .045 : 0; cap.BeginAnimation(KeyCapBorder.HoverAmountProperty, Motion.Enabled ? new DoubleAnimation(value, TimeSpan.FromMilliseconds(120)) : null); cap.HoverAmount = value;
    }
}
internal sealed class KeyCapBorder : Border
{
    internal static readonly DependencyProperty HoverAmountProperty = DependencyProperty.Register(nameof(HoverAmount), typeof(double), typeof(KeyCapBorder), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    internal double HoverAmount { get => (double)GetValue(HoverAmountProperty); set => SetValue(HoverAmountProperty, value); }
    public KeyCapBorder() { IsEnabledChanged += (_, _) => InvalidateVisual(); }
    protected override void OnRender(DrawingContext dc)
    {
        if (Background is not null && IsEnabled)
        {
            var brush = (Brush?)TryFindResource("Shadow");
            for (var i = 3; i > 0; i--) { dc.PushOpacity(.035); dc.DrawRoundedRectangle(brush, null, new Rect(-i * .45, 1 + i * .6, ActualWidth + i * .9, Math.Max(0, ActualHeight - 1)), CornerRadius.TopLeft, CornerRadius.TopLeft); dc.Pop(); }
        }
        base.OnRender(dc);
        if (Background is not null && IsEnabled && HoverAmount > 0) { dc.PushOpacity(HoverAmount); dc.DrawRoundedRectangle((Brush?)TryFindResource("Shadow"), null, new Rect(0, 0, ActualWidth, ActualHeight), CornerRadius.TopLeft, CornerRadius.TopLeft); dc.Pop(); }
    }
}
internal sealed class SoftSurface : Border
{
    private readonly string _kind;
    internal SoftSurface(UIElement? child = null, string brush = "Glass", double radius = 22, Thickness? padding = null)
    {
        _kind = brush; Child = child; CornerRadius = new(radius); BorderThickness = new(.7, .7, .7, 1);
        var space = padding ?? new Thickness(0);
        // The shell outline sits inside its 11 DIP inset, like the design's CSS shadow.
        Padding = brush == "Shell" ? new(Math.Max(0, space.Left - BorderThickness.Left), Math.Max(0, space.Top - BorderThickness.Top),
            Math.Max(0, space.Right - BorderThickness.Right), Math.Max(0, space.Bottom - BorderThickness.Bottom)) : space;
        if (brush == "GlassFlat") BorderThickness = new(0);
        SetResourceReference(BackgroundProperty, brush); SetResourceReference(BorderBrushProperty, brush == "Shell" ? "Edge" : "Inset");
    }
    protected override Geometry GetLayoutClip(Size layoutSlotSize)
    {
        var clip = new RectangleGeometry(new Rect(RenderSize), CornerRadius.TopLeft, CornerRadius.TopLeft); clip.Freeze(); return clip;
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 10 || ActualHeight < 10 || _kind is "Selection" or "GlassFlat") return;
        var inset = (Brush?)TryFindResource(_kind == "Shell" ? "Highlight" : "Inset");
        for (var i = 0; i < 3; i++) { dc.PushOpacity((3 - i) * .08); dc.DrawRoundedRectangle(null, new Pen(inset, .8), new Rect(1 + i * .55, 1 + i * .55, Math.Max(0, ActualWidth - 2 - i * 1.1), Math.Max(0, ActualHeight - 2 - i * 1.1)), Math.Max(1, CornerRadius.TopLeft - i), Math.Max(1, CornerRadius.TopLeft - i)); dc.Pop(); }
    }
}
internal static class SoftUi
{
    internal static TextBlock Text(string text, double size = 13, string color = "Text", bool bold = false)
    {
        var t = new TextBlock { Text = UiText.Safe(text), FontSize = size, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, color); t.SetResourceReference(TextBlock.FontFamilyProperty, "UiFont"); return t;
    }
    internal static TextBlock Title(string text, double size, string color = "Text", bool bold = false) =>
        Text(ConversationIdentity.Squash(text), size, color, bold);
    internal static StackPanel Stack(params UIElement[] children) { var s = new StackPanel(); foreach (var c in children) s.Children.Add(c); return s; }
    internal static Grid Columns(double[] widths, params UIElement[] children)
    {
        var g = new Grid(); foreach (var w in widths) g.ColumnDefinitions.Add(new() { Width = w < 0 ? new(-w, GridUnitType.Star) : new(w) });
        for (var i = 0; i < children.Length; i++) { Grid.SetColumn(children[i], i); g.Children.Add(children[i]); } return g;
    }
    // Compact buttons tighten icon and label spacing.
    internal static SoftButton Button(string text, string icon = "", Action? action = null, double height = 44, bool primary = false, bool compact = false)
    {
        var b = new SoftButton { Height = height, FontSize = 13, ForegroundKey = primary ? "PrimaryText" : "Ink" };
        var s = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (icon.Length > 0) { var i = Icon(icon, compact ? 13 : 16, "Button"); i.Margin = new(0, 0, text.Length > 0 ? (compact ? 2 : 5) : 0, 0); s.Children.Add(i); }
        if (text.Length > 0) { var t = Text(text, primary ? 14 : compact ? 11.5 : 13, primary ? "PrimaryText" : "Ink", primary); t.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) }); s.Children.Add(t); }
        b.Content = s; if (primary) b.SetResourceReference(Control.BackgroundProperty, "Primary");
        AutomationProperties.SetName(b, UiText.Safe(text)); if (action is not null) b.Click += (_, _) => action(); return b;
    }
    internal static SoftButton Round(string icon, string tip, Action? action = null, bool on = false)
    {
        var b = Button("", icon, action, 30, on);
        b.Width = 30; b.CornerRadius = new(15); b.ToolTip = tip; AutomationProperties.SetName(b, tip); return b;
    }

    [ThreadStatic] private static ControlTemplate? _titleButtonTemplate;

    private static ControlTemplate CreateTitleButtonTemplate()
    {
        var background = new FrameworkElementFactory(typeof(Border), "Outline");
        background.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        background.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        background.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        background.AppendChild(content);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = background };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("TitleHover"), "Outline"));
        template.Triggers.Add(hover);
        var focus = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focus.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("InkSecondary"), "Outline"));
        template.Triggers.Add(focus);
        return template;
    }

    internal static Button TitleButton(string icon, Action action)
    {
        var button = new Button { Width = 26, Height = 24, Template = _titleButtonTemplate ??= CreateTitleButtonTemplate(), Content = Icon(icon, 15, "Button") };
        button.SetResourceReference(Control.ForegroundProperty, "InkSecondary");
        button.Click += (_, _) => action();
        return button;
    }
    private static ControlTemplate RowTemplate()
    {
        var frame = new FrameworkElementFactory(typeof(Border));
        frame.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        frame.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var template = new ControlTemplate(typeof(Button)) { VisualTree = frame };
        template.Seal();
        return template;
    }
    internal static Button Row(UIElement? content = null)
    {
        // Templates are dispatcher-affine. Use one per WPF dispatcher, including fixture STA threads.
        return new Button { Template = _rowTemplate ??= RowTemplate(), Content = content, Focusable = false, Cursor = Cursors.Hand };
    }
    [ThreadStatic] private static ControlTemplate? _rowTemplate;
    internal static TextBlock RightText(string text, double size = 13, string color = "Text", bool bold = false)
    {
        var label = Text(text, size, color, bold);
        label.HorizontalAlignment = HorizontalAlignment.Right;
        label.TextAlignment = TextAlignment.Right;
        return label;
    }
    internal static Border Line(double left = 0, double right = 10)
    {
        var b = new Border { Height = 1, Margin = new(left, 0, right, -1) };
        b.SetResourceReference(Border.BackgroundProperty, "Line");
        return b;
    }
    internal static Grid TimelineDot(bool manager, bool last, double height = 27)
    {
        var grid = new Grid { Width = 18, Height = height };
        var line = new Border { Width = 1.4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, manager ? height / 2 : 0, 0, last ? height / 2 : 0) }; line.SetResourceReference(Border.BackgroundProperty, "Inset"); grid.Children.Add(line);
        var dot = new Border { Width = 11, Height = 11, CornerRadius = new(6), BorderThickness = new(1.8), VerticalAlignment = VerticalAlignment.Center }; dot.SetResourceReference(Border.BorderBrushProperty, "Accent"); if (manager) dot.SetResourceReference(Border.BackgroundProperty, "Accent"); grid.Children.Add(dot); return grid;
    }
    internal static FrameworkElement Bar(double fraction, double width = double.NaN, string color = "Accent", double fromFraction = 0)
    {
        var track = new Border { Height = 4, CornerRadius = new(2), Width = width, ClipToBounds = true };
        track.SetResourceReference(Border.BackgroundProperty, "Line");
        var fill = new Border { CornerRadius = new(2), HorizontalAlignment = HorizontalAlignment.Left };
        fill.SetResourceReference(Border.BackgroundProperty, color);
        track.SizeChanged += (_, _) => { var target = track.ActualWidth * Math.Clamp(fraction, 0, 1); var old = double.IsNaN(fill.Width) ? track.ActualWidth * Math.Clamp(fromFraction, 0, 1) : fill.Width; fill.BeginAnimation(FrameworkElement.WidthProperty, Motion.Enabled ? new DoubleAnimation(old, target, TimeSpan.FromMilliseconds(500)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } } : null); fill.Width = target; };
        track.Child = fill; return track;
    }
    private static readonly Dictionary<string, string> Paths = new()
    {
        ["ok"]="M4.5,12.8 L9.5,17.8 L19.5,7", ["no"]="M6,6 L18,18 M18,6 L6,18", 
        ["se"]="M2.5,13 L6.7,17.2 L15,7.5 M11.5,16.3 L12.5,17.2 L21,7.5", ["lock"]="M7.5,11 L16.5,11 Q19,11 19,13.5 L19,18 Q19,20.5 16.5,20.5 L7.5,20.5 Q5,20.5 5,18 L5,13.5 Q5,11 7.5,11 M8,11 L8,8 A4,4 0 0 1 16,8 L16,11",
        ["plus"]="M12,5 L12,19 M5,12 L19,12",
        ["find"]="M16.5,10.5 A6,6 0 1 1 4.5,10.5 A6,6 0 1 1 16.5,10.5 M15,15 L20,20", ["tree"]="M8.5,6 A2.5,2.5 0 1 1 3.5,6 A2.5,2.5 0 1 1 8.5,6 M20.5,12 A2.5,2.5 0 1 1 15.5,12 A2.5,2.5 0 1 1 20.5,12 M20.5,19 A2.5,2.5 0 1 1 15.5,19 A2.5,2.5 0 1 1 20.5,19 M6,8.5 L6,16 Q6,19 9,19 L15.5,19 M6,12 L15.5,12",
        ["fold"]="M6,15 L12,9 L18,15", ["open"]="M6,9 L12,15 L18,9", ["hand"]="M12,4 L12,13 M12,18.5 L12,19", ["run"]="M12,3.5 A8.5,8.5 0 1 0 20.5,12", ["err"]="M12,4 L2.8,20 L21.2,20 Z M12,10.5 L12,14.5 M12,17.2 L12,17.3", ["idle"]="M7,12 L17,12", ["more"]="M9,6 L15,12 L9,18", ["wait"]="M19.5,12 A7.5,7.5 0 1 1 4.5,12 A7.5,7.5 0 1 1 19.5,12",
        ["back"]="M4,12 A8,8 0 1 0 12,4 Q8,4 5.5,7.2 M4.5,3.5 L4.5,8 L9,8 M12,8 L12,12.5 L15,14.3", ["dir"]="M5.5,5 L9.5,5 L11.5,7.5 L18.5,7.5 Q20.5,7.5 20.5,9.5 L20.5,17 Q20.5,19 18.5,19 L5.5,19 Q3.5,19 3.5,17 L3.5,7 Q3.5,5 5.5,5 Z",
        ["gear"]=KeycapIcon.GearOutline, ["radio"]="M17,12 A5,5 0 1 1 7,12 A5,5 0 1 1 17,12",
        ["refresh"]="M19,10 A7.2,7.2 0 1 0 19,15 M19.5,5.5 L19.5,10.5 L14.5,10.5",
        ["minimize"]="M3,12 L21,12", ["close"]="M3,3 L21,21 M21,3 L3,21"
    };
    private static readonly Dictionary<string, StreamGeometry> Geometries = Paths.ToDictionary(p => p.Key, p =>
    { var source = Geometry.Parse(p.Value); var g = new StreamGeometry(); using (var c = g.Open()) { foreach (var f in PathGeometry.CreateFromGeometry(source).Figures) { c.BeginFigure(f.StartPoint, true, f.IsClosed); foreach (var segment in f.Segments) { if (segment is LineSegment l) c.LineTo(l.Point, true, false); else if (segment is PolyLineSegment pl) c.PolyLineTo(pl.Points, true, false); else if (segment is QuadraticBezierSegment q) c.QuadraticBezierTo(q.Point1, q.Point2, true, false); else if (segment is PolyBezierSegment pb) c.PolyBezierTo(pb.Points, true, false); else if (segment is BezierSegment bz) c.BezierTo(bz.Point1, bz.Point2, bz.Point3, true, false); else if (segment is ArcSegment a) c.ArcTo(a.Point, a.Size, a.RotationAngle, a.IsLargeArc, a.SweepDirection, true, false); } } } g.Freeze(); return g; });
    internal static FrameworkElement Icon(string kind, double size = 16, string color = "Accent")
    {
        var p = new System.Windows.Shapes.Path { Data = Geometries.GetValueOrDefault(kind, Geometries["idle"]), StrokeThickness = kind == "hand" ? 3 : 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        if (color == "Button") { var binding = new System.Windows.Data.Binding("Foreground") { RelativeSource = new(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) }; p.SetBinding(Shape.StrokeProperty, binding); }
        else p.SetResourceReference(Shape.StrokeProperty, color);
        var canvas = new Canvas { Width = 24, Height = 24 }; canvas.Children.Add(p); return new Viewbox { Width = size, Height = size, Child = canvas, VerticalAlignment = VerticalAlignment.Center, Tag = kind };
    }
}
