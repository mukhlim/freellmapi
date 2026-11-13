namespace FreeLLMAPI.Launcher;

/// <summary>
/// Clicks on the tray icon. A double-click with the left button shows or hides the window. A single left click opens the menu
/// once the double-click time has passed with no second click, so a double-click does not flash the menu first. A click that
/// closes the open menu acts at once, and the right button opens the menu at once.
/// </summary>
internal sealed class TrayClicks : IDisposable
{
    private readonly System.Windows.Forms.Timer _pending = new() { Interval = SystemInformation.DoubleClickTime };

    public TrayClicks(NotifyIcon tray, Func<bool> menuOpenOrJustClosed, Func<MouseButtons, Task> toggleMenu, Action dismissMenu, Action toggleWindow)
    {
        _pending.Tick += async (_, _) =>
        {
            _pending.Stop();
            await toggleMenu(MouseButtons.Left);
        };
        tray.MouseClick += async (_, e) =>
        {
            _pending.Stop();
            if (e.Button == MouseButtons.Left && !menuOpenOrJustClosed()) _pending.Start();
            else await toggleMenu(e.Button);
        };
        tray.MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            _pending.Stop();
            dismissMenu();
            toggleWindow();
        };
    }

    public void Dispose() => _pending.Dispose();
}
