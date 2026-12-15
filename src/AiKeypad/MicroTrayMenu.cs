using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AiKeypad;

// Retains the original native ContextMenuStrip, DPI-aware inset, font and rounded region.
internal sealed class MicroTrayMenu : ContextMenuStrip
{
    private Font? _menuFont;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Func<bool>? ShowPanelWithKeyboard { get; set; }
    public MicroTrayMenu()
    {
        ShowImageMargin = false;
        ShowCheckMargin = true;
        BackColor = Color.White;
        ForeColor = Color.FromArgb(47, 52, 56);
        Renderer = new ToolStripProfessionalRenderer(new Palette()) { RoundedEdges = false };
    }
    protected override Padding DefaultPadding
    {
        get
        {
            var native = base.DefaultPadding;
            var inset = LogicalToDeviceUnits(6);
            return new(native.Left + inset, inset, native.Right + inset, inset);
        }
    }
    protected override bool ProcessDialogKey(Keys keyData) =>
        ((keyData is Keys.Enter or Keys.Space) && ShowPanelWithKeyboard?.Invoke() == true) || base.ProcessDialogKey(keyData);
    protected override void OnOpening(CancelEventArgs e)
    {
        var previous = _menuFont;
        Font = _menuFont = (Font)SystemFonts.MenuFont!.Clone();
        previous?.Dispose();
        MinimumSize = new Size(LogicalToDeviceUnits(160), 0);
        base.OnOpening(e);
    }
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        var previous = Region;
        if (Width < 2 || Height < 2 || SystemInformation.HighContrast) Region = null;
        else
        {
            var diameter = Math.Min(16 * DeviceDpi / 96f, Math.Min(Width, Height));
            using var path = new GraphicsPath();
            path.AddArc(0, 0, diameter, diameter, 180, 90);
            path.AddArc(Width - diameter, 0, diameter, diameter, 270, 90);
            path.AddArc(Width - diameter, Height - diameter, diameter, diameter, 0, 90);
            path.AddArc(0, Height - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            Region = new Region(path);
        }
        previous?.Dispose();
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _menuFont?.Dispose(); _menuFont = null; }
    }
    private sealed class Palette : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.White;
        public override Color ImageMarginGradientBegin => Color.White;
        public override Color ImageMarginGradientMiddle => Color.White;
        public override Color ImageMarginGradientEnd => Color.White;
        public override Color MenuItemSelected => Color.FromArgb(234, 239, 235);
        public override Color MenuItemBorder => Color.FromArgb(220, 226, 221);
        public override Color MenuBorder => Color.FromArgb(220, 226, 221);
    }
}
