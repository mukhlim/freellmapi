using System.Drawing.Drawing2D;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace FreeLLMAPI.Launcher;

// The dashboard's network activity in the status bar: a bar that fills as the requests of the
// current burst finish, with the bytes received so far written in it. Read from the DevTools
// protocol's Network events. Empty when the page is done: short background polls (under
// NetShowAfter) never show, and EventSource streams, which never finish, are not counted.
internal sealed partial class MainForm
{
    private const int NetShowAfter = 250;  // ms a burst must last before the bar shows.
    private const int NetHoldFull = 500;   // ms a finished burst stays full before the bar empties.
    private const int NetMaxWidth = 400;   // px (logical): the bar's widest.

    // Takes all the space between the state detail and the labels on the right; the bar is drawn inside it (PaintNetProgress).
    private readonly PaintedStatusLabel _netProgress = new() { Spring = true };
    private readonly System.Windows.Forms.Timer _netShowTimer = new() { Interval = NetShowAfter };
    private readonly System.Windows.Forms.Timer _netIdleTimer = new() { Interval = NetHoldFull };
    private readonly Dictionary<string, long> _netPending = [];  // requestId → bytes counted so far.
    private int _netStarted, _netFinished;
    private long _netBytes;
    private double _netFraction;
    private bool _netNavigating, _netBurst, _netShown;

    private void BuildNetProgress()
    {
        _netProgress.Margin = new Padding(0, _netProgress.Margin.Top, 0, _netProgress.Margin.Bottom);
        _netProgress.AfterPaint += PaintNetProgress;
        _netShowTimer.Tick += (_, _) =>
        {
            _netShowTimer.Stop();
            if (!_netBurst) return;
            _netShown = true;
            _netProgress.Invalidate();
        };
        _netIdleTimer.Tick += (_, _) =>
        {
            _netIdleTimer.Stop();
            ResetNetBurst();
        };
    }

    private async Task WatchDashboardNetworkAsync(CoreWebView2 core)
    {
        core.NavigationStarting += (_, e) =>
        {
            if (e.Cancel) return; // Sent to the real browser instead.
            ResetNetBurst();
            _netNavigating = true;
            BeginNetBurst();
            // A page load the user asked for shows at once; a local one often takes under NetShowAfter.
            _netShowTimer.Stop();
            _netShown = true;
            _netProgress.Invalidate();
        };
        core.NavigationCompleted += (_, _) =>
        {
            _netNavigating = false;
            CheckNetIdle();
        };
        core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent").DevToolsProtocolEventReceived += (_, e) =>
        {
            using var json = JsonDocument.Parse(e.ParameterObjectAsJson);
            var root = json.RootElement;
            if (root.TryGetProperty("type", out var type) && type.GetString() == "EventSource") return;
            string id = root.GetProperty("requestId").GetString()!;
            if (!_netPending.TryAdd(id, 0)) return; // A redirect keeps its request id.
            _netStarted++;
            BeginNetBurst();
        };
        core.GetDevToolsProtocolEventReceiver("Network.dataReceived").DevToolsProtocolEventReceived += (_, e) =>
        {
            using var json = JsonDocument.Parse(e.ParameterObjectAsJson);
            var root = json.RootElement;
            string id = root.GetProperty("requestId").GetString()!;
            if (!_netPending.TryGetValue(id, out long counted)) return;
            // encodedDataLength is what crossed the wire; it can be 0 until the response ends.
            long bytes = root.GetProperty("encodedDataLength").GetInt64();
            if (bytes <= 0) bytes = root.GetProperty("dataLength").GetInt64();
            _netPending[id] = counted + bytes;
            _netBytes += bytes;
            if (_netShown) _netProgress.Invalidate();
        };
        core.GetDevToolsProtocolEventReceiver("Network.loadingFinished").DevToolsProtocolEventReceived += (_, e) =>
        {
            using var json = JsonDocument.Parse(e.ParameterObjectAsJson);
            var root = json.RootElement;
            string id = root.GetProperty("requestId").GetString()!;
            if (!_netPending.Remove(id, out long counted)) return;
            // The final size includes headers; add what the data events did not report.
            long total = root.GetProperty("encodedDataLength").GetInt64();
            if (total > counted) _netBytes += total - counted;
            _netFinished++;
            CheckNetIdle();
        };
        core.GetDevToolsProtocolEventReceiver("Network.loadingFailed").DevToolsProtocolEventReceived += (_, e) =>
        {
            using var json = JsonDocument.Parse(e.ParameterObjectAsJson);
            if (!_netPending.Remove(json.RootElement.GetProperty("requestId").GetString()!)) return;
            _netFinished++;
            CheckNetIdle();
        };
        await core.CallDevToolsProtocolMethodAsync("Network.enable", "{}");
    }

    private void BeginNetBurst()
    {
        _netIdleTimer.Stop();
        if (_netBurst) return;
        _netBurst = true;
        _netShowTimer.Stop();
        _netShowTimer.Start();
    }

    private void CheckNetIdle()
    {
        if (_netStarted > 0) _netFraction = Math.Max(_netFraction, (double)_netFinished / _netStarted);
        if (_netPending.Count > 0 || _netNavigating)
        {
            if (_netShown) _netProgress.Invalidate();
            return;
        }
        // Done: show it full for a moment, then empty the bar.
        _netFraction = 1;
        _netShowTimer.Stop();
        if (!_netShown)
        {
            ResetNetBurst();
            return;
        }
        _netProgress.Invalidate();
        _netIdleTimer.Stop();
        _netIdleTimer.Start();
    }

    private void ResetNetBurst()
    {
        _netShowTimer.Stop();
        _netIdleTimer.Stop();
        _netPending.Clear();
        _netStarted = _netFinished = 0;
        _netBytes = 0;
        _netFraction = 0;
        _netNavigating = _netBurst = false;
        if (_netShown)
        {
            _netShown = false;
            _netProgress.Invalidate();
        }
    }

    /// <summary>
    /// The black track is always there; the fill and the size only while a load shows. At most NetMaxWidth wide, centred on
    /// the status bar as far as the label's room allows (the labels either side are not the same width).
    /// </summary>
    private void PaintNetProgress(object? sender, PaintEventArgs e)
    {
        int insetX = LogicalToDeviceUnits(30), insetY = LogicalToDeviceUnits(2); // 30px spacer on each side.
        int room = _netProgress.Width - 2 * insetX - 1;
        int width = Math.Min(room, LogicalToDeviceUnits(NetMaxWidth));
        int centred = _statusBar.Width / 2 - _netProgress.Bounds.X - width / 2;
        int x = Math.Clamp(centred, insetX, insetX + room - width);
        var track = new Rectangle(x, insetY, width, _netProgress.Height - 2 * insetY - 1);
        if (track.Width <= 0 || track.Height <= 0) return;
        int radius = Math.Max(1, track.Height / 2); // Fully rounded: a pill.

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // The fill sits inside the black track, with a small gap all round.
        int gap = LogicalToDeviceUnits(2);
        var inner = Rectangle.Inflate(track, -gap, -gap);
        int fill = !_netShown || inner.Width <= 0 ? 0 : (int)Math.Round(inner.Width * Math.Clamp(_netFraction, 0, 1));
        var filled = new Rectangle(inner.X, inner.Y, fill, inner.Height + 1);
        using (var path = RoundedRect(track, radius))
        {
            using (var back = new SolidBrush(Theme.NetProgressBack)) g.FillPath(back, path);
            using var edge = new Pen(Theme.BorderColor);
            g.DrawPath(edge, path);
        }
        if (fill > 0)
        {
            // A pill too; never narrower than it is tall, so its ends stay round.
            using var innerPath = RoundedRect(new Rectangle(inner.X, inner.Y, Math.Max(fill, inner.Height), inner.Height), Math.Max(1, inner.Height / 2));
            using var bar = new SolidBrush(Theme.NetProgress);
            g.FillPath(bar, innerPath);
        }
        if (!_netShown) return; // Idle: an empty track, no text.

        // Light text over the black part, black over the yellow-green: readable on both.
        // Grayscale antialiasing: ClearType's coloured fringes show on the bright fill.
        _netFont ??= new Font(_statusBar.Font.FontFamily, 7.5f, FontStyle.Bold);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        string text = FormatBytes(_netBytes);
        var saved = g.Clip;
        g.SetClip(filled, CombineMode.Exclude);
        using (var light = new SolidBrush(Theme.PanelText)) g.DrawString(text, _netFont, light, track, format);
        g.Clip = saved;
        if (fill > 0)
        {
            g.SetClip(filled, CombineMode.Intersect);
            g.DrawString(text, _netFont, Brushes.Black, track, format);
            g.Clip = saved;
        }
    }

    private Font? _netFont;

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes / (1024.0 * 1024):0.00} MB",
    };
}

/// <summary>
/// A status label that can be drawn on: ToolStripStatusLabel.OnPaint never raises the Paint
/// event, so <see cref="AfterPaint"/> runs after the label has drawn itself.
/// </summary>
internal sealed class PaintedStatusLabel : ToolStripStatusLabel
{
    public event PaintEventHandler? AfterPaint;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        AfterPaint?.Invoke(this, e);
    }
}
