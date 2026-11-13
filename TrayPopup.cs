using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// The notification-area menu: the web UI's /tray page in a small borderless popup that
/// shares the panels' WebView2 environment and hardening. It loads hidden at startup so it
/// opens instantly, and closes when it loses focus, like a native menu.
/// </summary>
internal sealed class TrayPopup : Form
{
    private static readonly Color Chrome = Color.FromArgb(0x17, 0x1C, 0x26); // The page's canvas surface.

    private readonly WebView2 _view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Chrome };
    private long _dismissedAt;

    public TrayPopup()
    {
        Text = "FreeLLMAPI";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Chrome;
        Controls.Add(_view);
        Deactivate += (_, _) => Dismiss();
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return; // Alt+F4 only dismisses.
            e.Cancel = true;
            Dismiss();
        };
    }

    public async Task InitializeAsync(CoreWebView2Environment environment, WebHost host)
    {
        _ = Handle; // The popup's window must exist before the view's, which is created while hidden.
        await _view.EnsureCoreWebView2Async(environment);
        host.Harden(_view.CoreWebView2);
        _view.CoreWebView2.Navigate(host.Origin + "/tray");
    }

    /// <summary>
    /// Either mouse button toggles the menu. A click on the icon while the menu is open first
    /// takes focus from the menu, which dismisses it; that same click must not reopen it.
    /// </summary>
    public async Task ToggleAsync(Point anchor)
    {
        if (Visible)
        {
            Dismiss();
            return;
        }
        if (Environment.TickCount64 - _dismissedAt <= 300) return;

        var size = await PageSizeAsync();
        var bounds = Placement(anchor, size, Screen.FromPoint(anchor).WorkingArea, 8 * DeviceDpi / 96);
        SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        Show();
        SetForegroundWindow(Handle);
        Activate();
        _view.Focus(); // Keyboard: arrows move between items, Escape closes.
    }

    /// <summary>
    /// The icon's top-left corner on screen, so the menu lines up with the icon's left edge
    /// wherever it was clicked, and also when it was opened from the keyboard. The pointer when
    /// the shell cannot say (the icon sits in the closed overflow area, or the WinForms fields
    /// read here were renamed).
    /// </summary>
    public static Point AnchorOf(NotifyIcon icon)
    {
        if (IconWindow?.GetValue(icon) is NativeWindow { Handle: var window } && window != IntPtr.Zero
            && IconId?.GetValue(icon) is uint id)
        {
            var identifier = new NotifyIconIdentifier { Size = Marshal.SizeOf<NotifyIconIdentifier>(), Window = window, Id = id };
            if (Shell_NotifyIconGetRect(ref identifier, out var rect) == 0) return new Point(rect.Left, rect.Top);
        }
        return Cursor.Position;
    }

    // NotifyIcon keeps the window and id it registered with the shell private.
    private static readonly FieldInfo? IconWindow = typeof(NotifyIcon).GetField("_window", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? IconId = typeof(NotifyIcon).GetField("_id", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>The menu is open, or a click on the icon has just closed it; that click must not wait for a double-click.</summary>
    public bool OpenOrJustClosed => Visible || Environment.TickCount64 - _dismissedAt <= 300;

    public void Dismiss()
    {
        if (!Visible) return;
        _dismissedAt = Environment.TickCount64;
        Hide();
    }

    /// <summary>
    /// Above the anchor (AnchorOf), left edge on it, opening to the right; when that would pass
    /// the right edge it slides left only as far as needed, so the space to the right is used up
    /// first. Kept inside the monitor's working area — the part the taskbar does not cover,
    /// whichever edge it is on.
    /// </summary>
    private static Rectangle Placement(Point anchor, Size size, Rectangle area, int gap)
    {
        int x = Math.Clamp(anchor.X, area.Left + gap, Math.Max(area.Left + gap, area.Right - size.Width - gap));
        int y = Math.Clamp(anchor.Y - size.Height - gap, area.Top + gap, Math.Max(area.Top + gap, area.Bottom - size.Height - gap));
        return new Rectangle(new Point(x, y), size);
    }

    // The page's scale follows the display scale and Windows' text size, which WinForms does
    // not see, so the page states its size in device pixels (Tray.tsx, data-size).
    private async Task<Size> PageSizeAsync()
    {
        if (_view.CoreWebView2 is { } core
            && JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync("document.documentElement.dataset.size ?? null")) is { } size
            && size.Split('x') is [var w, var h]
            && int.TryParse(w, out int width) && int.TryParse(h, out int height)
            && width is > 0 and <= 2000 && height is > 0 and <= 2000)
            return new Size(width, height);
        return new Size(272 * DeviceDpi / 96, 300 * DeviceDpi / 96);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ClassStyle |= 0x00020000; // CS_DROPSHADOW, as native menus have.
            parameters.ExStyle |= 0x00000080;    // WS_EX_TOOLWINDOW: never in Alt+Tab.
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 11 rounds the popup like its own flyouts; the page draws the border itself.
        int round = 2, noBorder = unchecked((int)0xFFFFFFFE); // DWMWCP_ROUND, DWMWA_COLOR_NONE
        _ = DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        _ = DwmSetWindowAttribute(Handle, 34, ref noBorder, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public int Size;
        public IntPtr Window;
        public uint Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out IconRect rect);
}
