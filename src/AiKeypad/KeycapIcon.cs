using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace AiKeypad;

public sealed class KeycapIcon : FrameworkElement
{
    internal const string GearOutline = "M15.2,12 A3.2,3.2 0 1 1 8.8,12 A3.2,3.2 0 1 1 15.2,12 " +
        "M18.4,12 A6.4,6.4 0 1 1 5.6,12 A6.4,6.4 0 1 1 18.4,12 " +
        "M12,3 L12,5.6 M18.4,5.6 L16.5,7.5 M21,12 L18.4,12 M18.4,18.4 L16.5,16.5 " +
        "M12,21 L12,18.4 M5.6,18.4 L7.5,16.5 M3,12 L5.6,12 M5.6,5.6 L7.5,7.5";
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(string), typeof(KeycapIcon),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public KeycapIcon() { Width = 20; Height = 23; HorizontalAlignment = HorizontalAlignment.Center; IsHitTestVisible = false; }
    private static readonly Geometry[] Approve = GeometryPaths(
        "M12 4C7.582 4 4 7.582 4 12C4 16.418 7.582 20 12 20C16.418 20 20 16.418 20 12C20 7.582 16.418 4 12 4ZM2 12C2 6.477 6.477 2 12 2C17.523 2 22 6.477 22 12C22 17.523 17.523 22 12 22C6.477 22 2 17.523 2 12ZM16.076 7.932C16.527 8.25 16.636 8.874 16.318 9.325L11.568 16.076C11.393 16.324 11.115 16.479 10.812 16.498C10.509 16.517 10.214 16.397 10.01 16.173L7.51 13.423C7.139 13.014 7.169 12.382 7.577 12.01C7.986 11.639 8.618 11.669 8.99 12.077L10.65 13.904L14.682 8.175C15 7.723 15.624 7.614 16.076 7.932Z");
    private static readonly Geometry[] Reject = GeometryPaths(
        "M10.207 8.793a1 1 0 0 0-1.414 1.414L10.586 12l-1.793 1.793a1 1 0 1 0 1.414 1.414L12 13.414l1.793 1.793a1 1 0 0 0 1.414-1.414L13.414 12l1.793-1.793a1 1 0 0 0-1.414-1.414L12 10.586l-1.793-1.793Z",
        "M12 2C6.477 2 2 6.477 2 12s4.477 10 10 10 10-4.477 10-10S17.523 2 12 2ZM4 12a8 8 0 1 1 16 0 8 8 0 0 1-16 0Z");
    private static readonly Geometry Compose = GeometryPaths("M7 13 L7.7 10.4 L14.1 4 C14.8 3.3 15.8 3.3 16.5 4 C17.2 4.7 17.2 5.7 16.5 6.4 L10.1 12.8 Z")[0];
    private static Geometry[] GeometryPaths(params string[] paths) => paths.Select(path => { var g = Geometry.Parse(path); g.Freeze(); return g; }).ToArray();
    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        var brush = (Brush)GetValue(TextElement.ForegroundProperty);
        var pen = new Pen(brush, 1.35) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        context.PushTransform(new TranslateTransform(0, 1));
        if (Kind is "Approve" or "ApproveSession" or "ApproveAlways" or "Reject")
        {
            context.PushTransform(new ScaleTransform(20d / 24, 20d / 24));
            var paths = Kind == "Reject" ? Reject : Approve;
            foreach (var geometry in paths) context.DrawGeometry(brush, null, geometry);
            if (Kind == "ApproveSession") context.DrawLine(new Pen(brush, 1.4), new Point(9, 23), new Point(15, 23));
            if (Kind == "ApproveAlways") context.DrawEllipse(brush, null, new Point(21, 21), 2, 2);
            context.Pop();
        }
        else if (Kind == "NewSession")
        {
            context.DrawRoundedRectangle(null, pen, new Rect(3, 3, 12.5, 14), 2, 2);
            context.DrawGeometry(null, pen, Compose);
        }
        context.Pop();
    }
}
