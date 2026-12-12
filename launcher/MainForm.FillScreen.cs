using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Krypton.Toolkit;

namespace FreeLLMAPI.Launcher;

// A title-bar button next to minimize: the window as large as the screen it is on, but as a normal window rather than
// maximized, so it can still be dragged, snapped and resized from there. From maximized it comes back at that full size.
internal sealed partial class MainForm
{
    private readonly ButtonSpecAny _fillButton = new()
    {
        // True, not the default Container: Krypton disables the title bar's ButtonSpecs while the window is inactive, so a
        // first click on them did nothing (min/max/close are not affected).
        Edge = PaletteRelativeEdgeAlign.Far, Enabled = ButtonEnabled.True, UniqueName = "fill",
        ToolTipTitle = "Fill the screen", ToolTipBody = "As large as this screen, as a normal window: it can still be moved and resized.",
    };

    private void BuildFillButton()
    {
        _fillButton.Image = FillIcon();
        _fillButton.Click += (_, _) => FillScreen();
    }

    private void FillScreen()
    {
        var area = Screen.FromControl(this).WorkingArea;
        if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
        Bounds = area;
        // Windows keeps an invisible resize border around a normal window; grow by it so the visible frame meets the screen's edges.
        if (DwmGetWindowAttribute(Handle, ExtendedFrameBounds, out var frame, Marshal.SizeOf<Rect>()) == 0)
        {
            var outer = Bounds;
            int left = frame.Left - outer.Left, top = frame.Top - outer.Top, right = outer.Right - frame.Right, bottom = outer.Bottom - frame.Bottom;
            if (left > 0 || top > 0 || right > 0 || bottom > 0)
                Bounds = Rectangle.FromLTRB(area.Left - left, area.Top - top, area.Right + right, area.Bottom + bottom);
        }
    }

    /// <summary>
    /// A gap between groups of title-bar buttons (account | panes | window size): a disabled ButtonSpec with a transparent image,
    /// so it takes room but shows nothing, has no hover and takes no click.
    /// </summary>
    private ButtonSpecAny TitleBarSpacer() => new()
    {
        Edge = PaletteRelativeEdgeAlign.Far, Enabled = ButtonEnabled.False, Image = new Bitmap(LogicalToDeviceUnits(6), LogicalToDeviceUnits(16)),
    };

    /// <summary>Four corners pointing outward.</summary>
    private Bitmap FillIcon()
    {
        int size = LogicalToDeviceUnits(16);
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = size, w = Math.Max(1.2f, size / 11f), a = s * .14f, b = s * .86f, l = s * .3f;
        using var pen = new Pen(Theme.PanelText, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, [new PointF(a, a + l), new PointF(a, a), new PointF(a + l, a)]);
        g.DrawLines(pen, [new PointF(b - l, a), new PointF(b, a), new PointF(b, a + l)]);
        g.DrawLines(pen, [new PointF(b, b - l), new PointF(b, b), new PointF(b - l, b)]);
        g.DrawLines(pen, [new PointF(a + l, b), new PointF(a, b), new PointF(a, b - l)]);
        return bitmap;
    }

    private const int ExtendedFrameBounds = 9; // DWMWA_EXTENDED_FRAME_BOUNDS

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect value, int size);
}
