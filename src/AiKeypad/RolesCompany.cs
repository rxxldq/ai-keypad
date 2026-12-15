using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AiKeypad;

internal static class RolesCompany
{
    internal static UIElement Create()
    {
        var canvas = new Canvas { Width = 330, Height = 154, HorizontalAlignment = HorizontalAlignment.Center };
        // Path commands are transcribed from the supplied 330 by 138 illustration.
        void Add(string data, string stroke, double width, bool fill)
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(data), StrokeThickness = width, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false
            };
            path.SetResourceReference(Shape.StrokeProperty, stroke == "Ink" ? "RolesInk" : stroke);
            if (fill) path.SetResourceReference(Shape.FillProperty, "RolesKey");
            canvas.Children.Add(path);
        }
        Add("M47 41c-.4-7.600 5-13.200 12.200-13.100 7.400.1 12.300 5.700 11.900 12.900-.4 7.300-5.600 12.600-12.300 12.400-6.800-.2-11.500-5.200-11.800-12.200z", "Ink", 1.8, true);
        Add("M45.500 40c-.2-9.800 5.600-16.200 13.900-16.100 8.200.1 13.600 6.300 13.500 15.600", "Ink", 1.8, false);
        Add("M45.600 38.500v6.200M72.900 38.500v6.200", "Ink", 3.6, false);
        Add("M72.500 46c-.8 4.300-4 6-8.200 6.100", "Ink", 1.8, false);
        Add("M54.700 40.200v.6M63.800 40.200v.6M55.600 46c2.200 1.900 5 1.900 7.200-.1", "Ink", 1.8, false);
        Add("M38.500 82c.6-15 7.800-23.200 20.400-23.300 12.500-.1 20 8 20.900 23.100", "Ink", 1.8, true);
        Add("M27 82.300c21-.8 43.500-.7 64.300-.1M32 82.500l.4 15.500M86.300 82.500l-.3 15.500", "Ink", 1.8, false);
        Add("M12 12.500c5.600-.9 14.800-1 20.600-.1 2.500.4 3.600 1.800 3.700 4.300.1 3.200.1 5.200-.2 7.500-.3 2-1.600 2.900-3.800 3-1.800.2-3.300.2-4.800.2l-1 5.100-5.200-5c-3-.1-6-.1-8.700-.4-2.300-.3-3.500-1.400-3.700-3.700-.2-2.600-.2-4.800.1-7.300.3-2.200 1.200-3.300 3-3.600z", "Ink", 1.8, true);
        Add("M15.500 18c4.500-.3 9.500-.3 14 0M15.500 22.300c2.800-.2 5.800-.2 8.600 0", "Ink", 1.8, false);
        Add("M152 37.500c-.3-7.800 5.200-13.300 12.700-13.200 7.600.1 12.600 5.900 12.200 13.200-.4 7.500-5.700 12.800-12.600 12.600-7-.2-12-5.300-12.300-12.600z", "Ink", 1.8, true);
        Add("M152 33c4.200-1.200 5.800-5.200 10.500-5.500 5-.2 9.300 2.800 14 4.600", "Ink", 1.8, false);
        Add("M155.200 38.200c0-2.700 1.500-3.700 3.700-3.700s3.700 1.100 3.700 3.600-1.500 3.700-3.700 3.700-3.700-1.200-3.700-3.600zM166.500 38.200c0-2.700 1.500-3.700 3.700-3.700s3.700 1.100 3.700 3.600-1.500 3.700-3.700 3.700-3.700-1.200-3.700-3.600zM162.600 37.500c1.300-.8 2.600-.8 3.900 0M161.500 45.200c2 1 4.200 1 6.200-.1", "Ink", 1.8, false);
        Add("M143 98c-.6-24 5-41.500 21.600-41.600 16.700-.1 22.500 17.300 22 41.600", "Ink", 1.8, true);
        Add("M160.500 57l4.200 6.500 4.300-6.600M164.700 63.500l-.1 33.500", "Ink", 1.8, false);
        Add("M184.500 70c5.200-.6 8.600-4.200 11.800-9.200", "Ink", 1.8, false);
        Add("M194 62.500l8.500-14.500", "Ink", 4, false);
        Add("M198.800 45.500c-.8-4.300 1.700-7.700 6-8.300l-1 5.600 3.700 2 4.200-3.600c1.300 4.200-.9 8-5 8.700-3.500.6-6.700-1-7.900-4.400z", "Ink", 1.8, true);
        Add("M243.500 57.500c-.2-5 3.300-8.500 8-8.400 4.800.1 8 3.700 7.700 8.400-.2 4.800-3.600 8.200-8 8-4.400 0-7.500-3.300-7.700-8zM238 98c-.2-17 3.800-27.500 13.500-27.600 9.600 0 13.800 10.400 13.600 27.600", "Ink", 1.8, true);
        Add("M290 57.500c-.2-5 3.300-8.500 8-8.400 4.800.1 8 3.700 7.700 8.400-.2 4.800-3.600 8.200-8 8-4.400 0-7.500-3.300-7.700-8zM284.500 98c-.2-17 3.800-27.500 13.500-27.600 9.600 0 13.800 10.400 13.600 27.600", "Ink", 1.8, true);
        Add("M309.500 79c4.500-2.300 6.500-7 7.200-12.500", "Ink", 1.8, false);
        Add("M266.600 63.500c-.2-5 3.300-8.500 8-8.400 4.800.1 8 3.700 7.700 8.400-.2 4.800-3.600 8.200-8 8-4.400 0-7.500-3.300-7.700-8zM260.500 98c-.2-13.500 4-21.400 14-21.500 9.900 0 14.200 7.800 14 21.500", "Ink", 1.8, true);
        Add("M248.700 57v.5M254.300 57v.5M271.800 63v.5M277.400 63v.5M295.200 57v.5M300.800 57v.5M249.500 61c1.300.9 2.800.9 4 0M272.600 67c1.300.9 2.800.9 4 0M296 61c1.300.9 2.800.9 4 0", "Ink", 1.8, false);
        Add("M266 84.500c5.500-.4 11.500-.4 17 0l.2 13.400M266 84.500l-.2 13.400M269.500 89c3.300-.2 6.700-.2 10 0", "Ink", 1.8, true);
        Add("M99 71c10-3.500 22-4.200 33.500-2.300M128 64.500l5 4.300-5.600 3.600", "Accent", 1.8, false);
        Add("M204 76c8.500-2.600 16.500-2.800 25-1.200M224.500 70.500l5 4.400-5.600 3.500", "Accent", 1.8, false);
        foreach (var (role, x) in new[] { ("manager", 59), ("engineer", 165), ("interns", 275) })
        {
            var lines = new StackPanel { Width = 120 };
            foreach (var (suffix, size, brush) in new[] { ("name", 12.5, "Text"), ("level", 11.5, "Secondary"), ("work", 11.5, "Secondary") })
            {
                var text = SoftUi.Text(Loc.Get($"roles.{role}.{suffix}"), size, brush, suffix == "name");
                if (!Loc.IsChinese) text.FontFamily = new FontFamily("Segoe UI");
                text.TextAlignment = TextAlignment.Center;
                text.Height = 16;
                lines.Children.Add(text);
            }
            Canvas.SetLeft(lines, x - 60);
            Canvas.SetTop(lines, 105);
            canvas.Children.Add(lines);
        }
        return canvas;
    }
}
