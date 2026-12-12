using System.Drawing.Drawing2D;
using Krypton.Toolkit;

namespace FreeLLMAPI.Launcher;

// A header strip over each side, the same height so the two line up: over the dashboard a small browser bar (back, forward,
// reload, home, the address, open in the browser), over the control panel its name. Native, not another WebView2. Ported from
// the OmniRouter launcher.
internal sealed partial class MainForm
{
    private static readonly Color HeaderBack = Color.FromArgb(0x1A, 0x21, 0x2E);

    private Panel? _navBar;
    private KryptonButton? _navBack, _navForward, _navReload, _navHome, _navExternal;
    private KryptonTextBox? _navAddress;
    private Label? _controlsCaption;

    private int HeaderHeight => LogicalToDeviceUnits(46);

    /// <summary>The pane headers' height in screen pixels, for web panes that draw a header of their own (the Code pane).</summary>
    internal int HeaderPixels => _navBar?.Height is > 0 and var h ? h : HeaderHeight;

    private Panel NewHeader()
    {
        var header = new Panel
        {
            Dock = DockStyle.Top, Height = HeaderHeight, BackColor = HeaderBack,
            Padding = new Padding(LogicalToDeviceUnits(6), LogicalToDeviceUnits(8), LogicalToDeviceUnits(6), LogicalToDeviceUnits(9)),
        };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.BorderColor, 1);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };
        return header;
    }

    /// <summary>Called once the dashboard and the control panel's navigator are in place.</summary>
    private void BuildPaneHeaders()
    {
        // Over the dashboard.
        _navBar = NewHeader();
        _navBack = NavButton("back", "Back", () => { if (ShownCore() is { CanGoBack: true } core) core.GoBack(); });
        _navForward = NavButton("forward", "Forward", () => { if (ShownCore() is { CanGoForward: true } core) core.GoForward(); });
        _navReload = NavButton("reload", "Reload the page", () => ShownCore()?.Reload());
        _navHome = NavButton("home", "Go to the dashboard home", () => ShownCore()?.Navigate(DashboardUrl));
        _navExternal = NavButton("external", "Open this page in your browser", () => { if (DashboardPageUrl() is { } url) OpenExternal(url); });
        _navAddress = new KryptonTextBox { Dock = DockStyle.Fill, CueHint = { CueHintText = "Not running" } };
        _navAddress.StateCommon.Content.Font = new Font("Cascadia Mono", 9f);
        // A pill: rounded by half the box's height (the header's height less its padding), the text kept off the round ends.
        _navAddress.StateCommon.Border.DrawBorders = PaletteDrawBorders.All;
        _navAddress.StateCommon.Border.Rounding = (HeaderHeight - LogicalToDeviceUnits(17)) / 2f;
        _navAddress.StateCommon.Content.Padding = new Padding(LogicalToDeviceUnits(10), 0, LogicalToDeviceUnits(10), 0);
        _navAddress.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; NavigateFromAddress(); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; SyncNavBar(); _dashboard.Focus(); }
        };
        _navAddress.GotFocus += (_, _) => BeginInvoke(() => _navAddress.SelectAll());

        // Docked right-to-left / left-to-right: Fill last in z-order (added first) so it takes what is left.
        var gap = new Panel { Dock = DockStyle.Left, Width = LogicalToDeviceUnits(6), BackColor = HeaderBack };
        var gapRight = new Panel { Dock = DockStyle.Right, Width = LogicalToDeviceUnits(4), BackColor = HeaderBack };
        _navBar.Controls.Add(_navAddress);
        _navBar.Controls.Add(gap);
        _navBar.Controls.Add(gapRight);
        _navBar.Controls.Add(_navExternal);
        foreach (var b in new[] { _navHome, _navReload, _navForward, _navBack }) _navBar.Controls.Add(b);
        _navExternal.Dock = DockStyle.Right;
        _contentSplit.Panel1.Controls.Add(_navBar);
        _webFallback.BringToFront();
        _dashboard.BringToFront();

        // Over the control panel.
        var controlsHeader = NewHeader();
        controlsHeader.Padding = new Padding(LogicalToDeviceUnits(12), 0, LogicalToDeviceUnits(12), 1); // the bottom pixel stays free for the line
        var caption = new Label
        {
            Dock = DockStyle.Left, AutoSize = false, Width = LogicalToDeviceUnits(160), TextAlign = ContentAlignment.MiddleLeft,
            Text = "CONTROL", ForeColor = Theme.PanelText, BackColor = HeaderBack, Font = new Font("Cascadia Mono", 9.5f, FontStyle.Bold),
        };
        _controlsCaption = new Label
        {
            Dock = DockStyle.Fill, AutoSize = false, TextAlign = ContentAlignment.MiddleRight,
            ForeColor = Color.FromArgb(0x8B, 0x95, 0xA7), BackColor = HeaderBack, Font = new Font("Segoe UI", 9f),
        };
        controlsHeader.Controls.Add(_controlsCaption);
        controlsHeader.Controls.Add(caption);
        _mainSplit.Panel2.Controls.Add(controlsHeader);
        _controlsNavigator.BringToFront();
        _controlsNavigator.SelectedPageChanged += (_, _) => SyncControlsCaption();
        SyncControlsCaption();
        SyncNavBar();
    }

    private void SyncControlsCaption()
    {
        if (_controlsCaption != null) _controlsCaption.Text = _controlsNavigator.SelectedPage?.Text ?? "";
    }

    /// <summary>Keeps the bar in step with the dashboard; hooked once its WebView2 is ready.</summary>
    private void WatchDashboardNavigation()
    {
        var core = _dashboard.CoreWebView2;
        core.SourceChanged += (_, _) => SyncNavBar();
        core.HistoryChanged += (_, _) => SyncNavBar();
        core.NavigationCompleted += (_, _) => SyncNavBar();
        SyncNavBar();
    }

    private Microsoft.Web.WebView2.Core.CoreWebView2? ShownCore() => _dashboardReady ? _dashboard.CoreWebView2 : null;

    /// <summary>
    /// The page the dashboard pane is on (a FreeLLMAPI page or its GitHub releases), or null while
    /// it shows the launcher's placeholder.
    /// </summary>
    private string? DashboardPageUrl() =>
        ShownCore()?.Source is { Length: > 0 } source && (IsServedDashboardUrl(source) || IsReleasesUrl(source)) ? source : null;

    private void SyncNavBar()
    {
        if (_navBar == null) return;
        var core = ShownCore();
        string? page = DashboardPageUrl();
        _navBack!.Enabled = page != null && core?.CanGoBack == true;
        _navForward!.Enabled = page != null && core?.CanGoForward == true;
        _navReload!.Enabled = page != null;
        _navHome!.Enabled = page != null;
        _navExternal!.Enabled = page != null;
        _navAddress!.Enabled = page != null;
        if (!_navAddress.ContainsFocus) _navAddress.Text = page ?? "";
    }

    /// <summary>Enter in the address: a full URL, or a path on the dashboard (e.g. /keys).</summary>
    private void NavigateFromAddress()
    {
        if (ShownCore() is not { } core || DashboardPageUrl() is null) return;
        string typed = _navAddress!.Text.Trim();
        if (typed.Length == 0) { SyncNavBar(); return; }
        // Paths are the dashboard's, also while the pane shows the releases on GitHub.
        var origin = new Uri(DashboardUrl).GetLeftPart(UriPartial.Authority);
        string target = typed.StartsWith('/') ? origin + typed
            : Uri.TryCreate(typed, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https" ? abs.ToString()
            : Uri.TryCreate("http://" + typed, UriKind.Absolute, out var bare) && bare.Host.Contains('.') ? bare.ToString()
            : origin + "/" + typed;
        core.Navigate(target); // NavigationStarting sends anything not local to the browser, as it does for links
        _dashboard.Focus();
    }

    private KryptonButton NavButton(string iconName, string tip, Action click)
    {
        var button = new KryptonButton
        {
            Dock = DockStyle.Left, Width = LogicalToDeviceUnits(30), ButtonStyle = ButtonStyle.ButtonSpec, Text = "",
            Values = { Image = NavIcon(iconName, Theme.PanelText), Text = "" },
            ToolTipValues = { EnableToolTips = true, Heading = tip, Description = "" },
        };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The bar's glyphs, drawn at the screen's scale.</summary>
    private Bitmap NavIcon(string name, Color color)
    {
        int size = LogicalToDeviceUnits(16);
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = size, w = Math.Max(1.4f, size / 9f);
        using var pen = new Pen(color, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        switch (name)
        {
            case "back":
                g.DrawLines(pen, [new PointF(s * .55f, s * .22f), new PointF(s * .28f, s * .5f), new PointF(s * .55f, s * .78f)]);
                g.DrawLine(pen, s * .3f, s * .5f, s * .8f, s * .5f);
                break;
            case "forward":
                g.DrawLines(pen, [new PointF(s * .45f, s * .22f), new PointF(s * .72f, s * .5f), new PointF(s * .45f, s * .78f)]);
                g.DrawLine(pen, s * .2f, s * .5f, s * .7f, s * .5f);
                break;
            case "reload":
                g.DrawArc(pen, s * .2f, s * .2f, s * .6f, s * .6f, -60, 300);
                g.DrawLines(pen, [new PointF(s * .62f, s * .12f), new PointF(s * .68f, s * .27f), new PointF(s * .53f, s * .33f)]);
                break;
            case "home":
                g.DrawLines(pen, [new PointF(s * .14f, s * .48f), new PointF(s * .5f, s * .16f), new PointF(s * .86f, s * .48f)]);
                g.DrawLines(pen, [new PointF(s * .26f, s * .4f), new PointF(s * .26f, s * .84f), new PointF(s * .74f, s * .84f), new PointF(s * .74f, s * .4f)]);
                break;
            case "external":
                g.DrawLines(pen, [new PointF(s * .45f, s * .2f), new PointF(s * .2f, s * .2f), new PointF(s * .2f, s * .8f), new PointF(s * .8f, s * .8f), new PointF(s * .8f, s * .55f)]);
                g.DrawLine(pen, s * .48f, s * .52f, s * .82f, s * .18f);
                g.DrawLines(pen, [new PointF(s * .6f, s * .18f), new PointF(s * .82f, s * .18f), new PointF(s * .82f, s * .4f)]);
                break;
        }
        return bitmap;
    }
}
