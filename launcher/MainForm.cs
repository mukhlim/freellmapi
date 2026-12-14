using System.Net;
using System.Net.ServerSentEvents;
using System.Runtime.InteropServices;
using Krypton.Toolkit;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FreeLLMAPI.Launcher;

internal enum ServerState { Stopped, Starting, Running, External, Crashed, Busy }

/// <summary>
/// The native shell: a Krypton window with split containers and a status bar, plus the tray.
/// Every pane is a WebView2 — the FreeLLMAPI dashboard, and the React control panel and log
/// served by <see cref="WebHost"/>. Server logic lives in MainForm.Server.cs.
/// </summary>
internal sealed partial class MainForm : KryptonForm
{
    private static readonly Dictionary<ServerState, Color> StateColors = new()
    {
        [ServerState.Stopped] = Color.FromArgb(0x9E, 0x9E, 0x9E),
        [ServerState.Starting] = Color.FromArgb(0xF9, 0xA8, 0x25),
        [ServerState.Running] = Color.FromArgb(0x43, 0xA0, 0x47),
        [ServerState.External] = Color.FromArgb(0x1E, 0x88, 0xE5),
        [ServerState.Crashed] = Color.FromArgb(0xE5, 0x39, 0x35),
        [ServerState.Busy] = Color.FromArgb(0xF9, 0xA8, 0x25),
    };

    private readonly EventHub _events = new();
    private readonly UiState _ui = new();
    private readonly WebHost _host;
    private readonly System.Windows.Forms.Timer _healthTimer = new() { Interval = 2000 };
    private readonly Icon _appIcon;
    private readonly Dictionary<ServerState, Icon> _trayIcons = [];
    private readonly Dictionary<ServerState, Bitmap> _dotImages = [];
    private CoreWebView2Environment? _webEnv;

    private bool _startHidden;
    private bool _initialized;
    private bool _panelsStarted;
    private bool _dashboardReady;
    private bool _showingDashboard;
    private bool _exiting;
    private bool _logSized;

    // Content (left) | control panel (right), with a draggable splitter between them.
    private readonly KryptonSplitContainer _mainSplit = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2, SplitterWidth = 6 };
    // Dashboard (top) | log (bottom), the log collapsed until asked for.
    private readonly KryptonSplitContainer _contentSplit = new()
    {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
        FixedPanel = FixedPanel.Panel2,
        SplitterWidth = 6,
        Panel2Collapsed = true,
    };

    private readonly WebView2 _dashboard = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Page };
    private readonly WebView2 _logView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
    private readonly WebView2 _controlsView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.PanelBack };
    private readonly KryptonLabel _webFallback = new() { Dock = DockStyle.Fill, AutoSize = false, Visible = false };

    // Title-bar pane toggles, as in NineRouterOS: filled while shown, outline while hidden.
    private readonly ButtonSpecAny _panelButton = new() { Edge = PaletteRelativeEdgeAlign.Far, Enabled = ButtonEnabled.True, UniqueName = "panel" };
    private readonly ButtonSpecAny _logButton = new() { Edge = PaletteRelativeEdgeAlign.Far, Enabled = ButtonEnabled.True, UniqueName = "log" };
    private Bitmap? _panelShownIcon;
    private Bitmap? _panelHiddenIcon;
    private Bitmap? _logShownIcon;
    private Bitmap? _logHiddenIcon;

    // Status bar: state (coloured dot + title), detail, and where/what the server runs on.
    private readonly KryptonStatusStrip _statusBar = new();
    private readonly ToolStripStatusLabel _statusText = new()
    {
        ImageScaling = ToolStripItemImageScaling.None,
        TextImageRelation = TextImageRelation.ImageBeforeText,
    };
    // Sized to its text: the network progress after it takes the rest of the strip.
    private readonly ToolStripStatusLabel _statusDetail = new() { TextAlign = ContentAlignment.MiddleLeft };
    // Separated by a dim line drawn on their left edge (SeparateStatusLabel).
    private readonly PaintedStatusLabel _upstreamInfo = new();
    private readonly PaintedStatusLabel _bindInfo = new();
    private readonly PaintedStatusLabel _nodeInfo = new();

    private readonly NotifyIcon _tray = new();
    private TrayClicks? _trayClicks;
    private readonly TrayPopup _trayPopup = new();

    public MainForm(bool startHidden)
    {
        _startHidden = startHidden;
        _ = Code; // The Code API is mapped with the web host's routes.
        _host = new WebHost(this, _events, _ui);
        using (var iconStream = typeof(MainForm).Assembly.GetManifestResourceStream("app.ico")!)
            _appIcon = new Icon(iconStream);

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"FreeLLMAPI {AppVersion}";
        Icon = _appIcon;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1280, 800);
        MinimumSize = new Size(900, 600);
        BuildTitleBarButtons();

        _webFallback.StateCommon.ShortText.TextH = PaletteRelativeAlign.Center;
        _webFallback.StateCommon.ShortText.TextV = PaletteRelativeAlign.Center;
        _contentSplit.Panel1.Controls.Add(_dashboard);
        _contentSplit.Panel1.Controls.Add(_webFallback);
        BuildCodeButton();
        _mainSplit.Panel1.Controls.Add(_contentSplit);
        BuildPanelPages();
        BuildPaneHeaders();
        Controls.Add(_mainSplit);
        BuildStatusBar();
        Controls.Add(_statusBar);
        AllowStatusStripMerge = true;
        ResumeLayout(false);
        PerformLayout();

        _tray.Icon = _appIcon;
        _tray.Text = "FreeLLMAPI";
        _tray.Visible = true;
        _trayClicks = new TrayClicks(_tray, () => _trayPopup.OpenOrJustClosed, async _ =>
        {
            try { await _trayPopup.ToggleAsync(TrayPopup.AnchorOf(_tray)); }
            catch (Exception error) when (error is COMException or InvalidOperationException) { Log("Tray menu: " + error.Message); }
        }, _trayPopup.Dismiss, ToggleWindow);

        _server.Output += line => _events.Log(AnsiEscape.Replace(line, ""));
        _server.UnexpectedExit += code => BeginInvoke(() => OnServerCrashed(code));
        _serviceLog = new ServiceLogTail((time, line) => _events.Log(AnsiEscape.Replace(line, ""), time));
        _healthTimer.Tick += async (_, _) => await RefreshStateAsync();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // Sizes are only real once the form is laid out; the right panel keeps its width on resize.
        _mainSplit.Panel2MinSize = LogicalToDeviceUnits(300);
        _mainSplit.Panel1MinSize = LogicalToDeviceUnits(360);
        ApplyPanelWidth();
        UpdatePaneButtons();

        // Remember where the user drags the splitters — only a drag (SplitterMoving first), not a
        // move forced by shrinking the window below the panes' minimum sizes.
        bool draggingPanel = false, draggingLog = false;
        _mainSplit.SplitterMoving += (_, _) => draggingPanel = true;
        _mainSplit.SplitterMoved += (_, _) =>
        {
            if (!draggingPanel) return;
            draggingPanel = false;
            _ui.SetPanelWidth(ToLogical(_mainSplit.Width - _mainSplit.SplitterDistance - _mainSplit.SplitterWidth));
        };
        _contentSplit.SplitterMoving += (_, _) => draggingLog = true;
        _contentSplit.SplitterMoved += (_, _) =>
        {
            if (!draggingLog || _contentSplit.Panel2Collapsed) return;
            draggingLog = false;
            _ui.SetLogHeight(ToLogical(_contentSplit.Height - _contentSplit.SplitterDistance - _contentSplit.SplitterWidth));
        };
    }

    private int ToLogical(int deviceUnits) => (int)Math.Round(deviceUnits * 96.0 / DeviceDpi);

    private void BuildTitleBarButtons()
    {
        AllowButtonSpecToolTips = true;
        _panelButton.Click += (_, _) => ShowPanel(_mainSplit.Panel2Collapsed);
        _logButton.Click += (_, _) => ShowLog(_contentSplit.Panel2Collapsed);
        BuildAccountButton();
        BuildFillButton();
        ButtonSpecs.AddRange([_accountButton, TitleBarSpacer(), _codeButton, TitleBarSpacer(), _logButton, _panelButton, TitleBarSpacer(), _fillButton]);
    }

    private void ApplyPanelWidth()
    {
        int maxPanel = _mainSplit.Width - _mainSplit.Panel1MinSize - _mainSplit.SplitterWidth;
        int panel = Math.Clamp(LogicalToDeviceUnits(_ui.PanelWidth ?? 360), _mainSplit.Panel2MinSize, Math.Max(_mainSplit.Panel2MinSize, maxPanel));
        _mainSplit.SplitterDistance = _mainSplit.Width - panel - _mainSplit.SplitterWidth;
    }

    private void ShowPanel(bool shown)
    {
        if (shown && _mainSplit.Panel2Collapsed)
        {
            _mainSplit.Panel2Collapsed = false;
            ApplyPanelWidth(); // The window may have changed size while the panel was hidden.
        }
        else if (!shown) _mainSplit.Panel2Collapsed = true;
        UpdatePaneButtons();
    }

    private void UpdatePaneButtons()
    {
        _panelShownIcon ??= PaneIcon(filled: true, bottom: false);
        _panelHiddenIcon ??= PaneIcon(filled: false, bottom: false);
        _logShownIcon ??= PaneIcon(filled: true, bottom: true);
        _logHiddenIcon ??= PaneIcon(filled: false, bottom: true);
        _panelButton.Image = _mainSplit.Panel2Collapsed ? _panelHiddenIcon : _panelShownIcon;
        _panelButton.ToolTipTitle = _mainSplit.Panel2Collapsed ? "Show the control panel" : "Hide the control panel";
        _logButton.Image = _contentSplit.Panel2Collapsed ? _logHiddenIcon : _logShownIcon;
        _logButton.ToolTipTitle = _contentSplit.Panel2Collapsed ? "Show the log panel" : "Hide the log panel";
    }

    /// <summary>A window outline with its right or bottom pane marked off, filled while that pane shows.</summary>
    private Bitmap PaneIcon(bool filled, bool bottom)
    {
        int size = LogicalToDeviceUnits(16);
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float stroke = Math.Max(1f, size / 12f);
        var frame = new RectangleF(size * 0.08f, size * 0.2f, size * 0.84f, size * 0.6f);
        using var brush = new SolidBrush(Theme.PanelText);
        using var pen = new Pen(Theme.PanelText, stroke);
        if (bottom)
        {
            float split = frame.Bottom - frame.Height * 0.38f;
            if (filled) g.FillRectangle(brush, frame.Left, split, frame.Width, frame.Bottom - split);
            g.DrawLine(pen, frame.Left, split, frame.Right, split);
        }
        else
        {
            float split = frame.Right - frame.Width * 0.38f;
            if (filled) g.FillRectangle(brush, split, frame.Top, frame.Right - split, frame.Height);
            g.DrawLine(pen, split, frame.Top, split, frame.Bottom);
        }
        g.DrawRectangle(pen, frame.X, frame.Y, frame.Width, frame.Height);
        return bitmap;
    }

    private void BuildStatusBar()
    {
        _statusText.Font = new Font(_statusBar.Font, FontStyle.Bold);
        _statusDetail.LinkColor = Theme.Link;
        _statusDetail.ActiveLinkColor = Color.White;
        _statusDetail.LinkBehavior = LinkBehavior.HoverUnderline;
        _statusDetail.Click += (_, _) => { if (_statusDetail.IsLink) OpenInBrowser(); };
        BuildNetProgress();
        _statusBar.Items.AddRange([_statusText, _statusDetail, _netProgress, _upstreamInfo, _bindInfo, _nodeInfo]);
        foreach (var label in new[] { _upstreamInfo, _bindInfo, _nodeInfo }) SeparateStatusLabel(label);
    }

    /// <summary>
    /// The same space on both sides of the text, and a 1px dim line on the left edge instead of
    /// the etched border, whose light half stood out on the dark strip.
    /// </summary>
    private void SeparateStatusLabel(PaintedStatusLabel label)
    {
        int pad = LogicalToDeviceUnits(7);
        label.BorderSides = ToolStripStatusLabelBorderSides.None;
        label.Padding = new Padding(pad, 0, pad, 0);
        label.Margin = new Padding(0, label.Margin.Top, 0, label.Margin.Bottom);
        label.AfterPaint += (_, e) =>
        {
            int inset = LogicalToDeviceUnits(4);
            using var pen = new Pen(Theme.StatusSeparator);
            e.Graphics.DrawLine(pen, 0, inset, 0, label.Height - inset - 1);
        };
    }

    // ───────────────────────────── Lifecycle ─────────────────────────────

    protected override void SetVisibleCore(bool value)
    {
        if (_startHidden)
        {
            // Started from Windows login with --minimized: live in the tray only.
            _startHidden = false;
            if (!IsHandleCreated) CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
        if (value && _webEnv != null) BeginInvoke(async () => await StartPanelsAsync());
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_initialized) return;
        _initialized = true;
        BeginInvoke(async () => await InitializeAsync());
    }

    private async Task InitializeAsync()
    {
        ListenForShellRequests();
        Log($"FreeLLMAPI Launcher {AppVersion}");
        ResolveNode();
        ResolveUpstream();
        Log(Locator.IsRepo(_settings.RepoPath)
            ? $"Folder: {_settings.RepoPath}"
            : "Folder FreeLLMAPI belum di-set. Buka Settings untuk memilihnya.");

        await _host.StartAsync();
        SyncCodePort();
        await Code.StartAsync();
        try
        {
            string dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FreeLLMAPI Launcher", "WebView2");
            _webEnv = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _trayPopup.InitializeAsync(_webEnv, _host);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Dialogs.Show(this, "WebView2 Runtime not found.\n\nInstall dari go.microsoft.com/fwlink/p/?LinkId=2124703 lalu buka launcher lagi.",
                "FreeLLMAPI", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _exiting = true;
            Close();
            return;
        }

        _bundledServiceHash = ServiceSetup.FileHash(ServiceSetup.BundledExe);
        await RefreshStateAsync();
        _healthTimer.Start();
        await StartUpdateChecksAsync();
        if (Visible) await StartPanelsAsync();

        // An installed service starts with Windows instead.
        if (_settings.AutoStartServer && !ServiceMode && _state == ServerState.Stopped && Locator.IsRepo(_settings.RepoPath))
        {
            var result = await StartServerAsync();
            if (!result.Ok) Log(result.NeedsBuild ? "FreeLLMAPI belum di-install/di-build. Klik \"Install & build\"." : result.Error ?? "");
        }
    }

    /// <summary>The panes load on first show: a launch into the tray needs only the tray menu.</summary>
    private async Task StartPanelsAsync()
    {
        if (_panelsStarted || _webEnv == null) return;
        _panelsStarted = true;
        await InitPanelAsync(_controlsView, "/controls/server");
        await InitPanelAsync(_logView, "/log/process");
        await InitDashboardAsync();
        // A tab may have been selected while the initial panes were loading.
        await InitSelectedControlsAsync();
        await InitSelectedLogAsync();
        await RestoreCodeAsync();
        // If the server was already ready before the dashboard pane existed,
        // make sure it actually loads the dashboard now.
        UpdateDashboard();
    }

    private async Task InitPanelAsync(WebView2 view, string route)
    {
        _ = view.Handle; // The log pane starts collapsed; its view still needs a window to initialise.
        await view.EnsureCoreWebView2Async(_webEnv);
        _host.Harden(view.CoreWebView2);
        await PageChrome.ApplyAsync(view.CoreWebView2);
        TrackZoom(view, route.StartsWith("/log", StringComparison.Ordinal) ? "log" : route.StartsWith("/code", StringComparison.Ordinal) ? "code" : "controls");
        view.CoreWebView2.Navigate(_host.Origin + route);
    }

    /// <summary>A second launch asks this one to show itself, or (--exit) to shut down cleanly.</summary>
    private void ListenForShellRequests()
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ExitEventName);
        var thread = new Thread(() =>
        {
            WaitHandle[] requests = [show, exit];
            while (true)
            {
                if (WaitHandle.WaitAny(requests) == 0)
                {
                    BeginInvoke(ShowWindow);
                    continue;
                }
                BeginInvoke(async () => await ExitAsync());
                return;
            }
        })
        { IsBackground = true, Name = "shell-request-listener" };
        thread.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            // The X button keeps the server running in the tray.
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _tray.Visible = false;
        _tray.Dispose();
        _trayClicks?.Dispose();
        _trayPopup.Dispose();
        _panelButton.Image = null;
        _logButton.Image = null;
        _panelShownIcon?.Dispose();
        _panelHiddenIcon?.Dispose();
        _logShownIcon?.Dispose();
        _logHiddenIcon?.Dispose();
        DisposeCodeIcons();
        base.OnFormClosed(e);
    }

    /// <summary>A double-click on the tray icon: hides a shown window to the tray, as the X button does, and shows a hidden or minimized one.</summary>
    private void ToggleWindow()
    {
        if (Visible && WindowState != FormWindowState.Minimized) Close();
        else ShowWindow();
    }

    private void ShowWindow()
    {
        _trayPopup.Dismiss();
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _trayPopup.Dismiss();
        _healthTimer.Stop();
        _updateTimer.Stop();
        // Only the node the launcher runs itself; an installed service keeps running.
        await _server.StopAsync();
        _serviceLog.Dispose();
        await Code.DisposeAsync();
        await _host.DisposeAsync();
        Close();
    }

    // ───────────────────────────── Shell bridge (for WebHost) ─────────────────────────────

    /// <summary>Runs <paramref name="work"/> on the UI thread, where all launcher state lives.</summary>
    internal Task<T> OnUi<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception error) { done.SetException(error); }
        });
        return done.Task;
    }

    internal Task<T> OnUiAsync<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(async () =>
        {
            try { done.SetResult(await work()); }
            catch (Exception error) { done.SetException(error); }
        });
        return done.Task;
    }

    /// <summary>What a newly connected panel needs before any live event.</summary>
    internal IEnumerable<SseItem<object>> InitialEvents()
    {
        if (Volatile.Read(ref _published) is { } state) yield return new SseItem<object>(state, "state");
        if (Volatile.Read(ref _lastOperation) is { } operation) yield return new SseItem<object>(operation, "operation");
    }

    internal OpResult WindowCommand(string command)
    {
        switch (command)
        {
            case "show": ShowWindow(); break;
            case "dismiss": _trayPopup.Dismiss(); break;
            case "change-password": OpenChangePassword(); break;
            case "exit":
                if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
                BeginInvoke(async () => await ExitAsync());
                break;
            default: return OpResult.Fail("Unknown command.");
        }
        return OpResult.Success;
    }

    internal string? PickFolder(string? initial)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Pilih folder hasil clone FreeLLMAPI (berisi package.json dan folder server).",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(initial) ? initial : "",
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    internal string? PickNode()
    {
        using var dialog = new OpenFileDialog { Filter = "node.exe|node.exe", Title = "Pilih node.exe" };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
    }

    internal OpResult ShowLog(bool visible)
    {
        _contentSplit.Panel2Collapsed = !visible;
        _logVisible = visible;
        UpdatePaneButtons();
        if (visible && !_logSized)
        {
            _logSized = true;
            int log = LogicalToDeviceUnits(_ui.LogHeight ?? 260);
            _contentSplit.SplitterDistance = Math.Max(_contentSplit.Panel1MinSize, _contentSplit.Height - log - _contentSplit.SplitterWidth);
        }
        PublishState();
        return OpResult.Success;
    }

    internal OpResult ReloadDashboard()
    {
        if (_dashboardReady && _showingDashboard) _dashboard.Reload();
        return OpResult.Success;
    }

    // ───────────────────────────── Status bar & tray icon ─────────────────────────────

    private void ShowStatus(ServerState state, string title, string detail)
    {
        _statusText.Image = DotImage(state);
        _statusText.Text = title;
        _statusDetail.Text = detail;
        _statusDetail.IsLink = state is ServerState.Running or ServerState.External;
        _bindInfo.Text = (ServiceMode ? "Service · " : CurrentAllowLan ? "LAN · " : "Local · ") + $"{CurrentHost}:{CurrentPort}";
        ShowUpdateStatus();
        _nodeInfo.Text = _nodeVersion != null ? $"Node v{_nodeVersion}" : "Node not found";
        _tray.Icon = TrayIconFor(state);
        _tray.Text = $"FreeLLMAPI — {title}".Length > 63 ? "FreeLLMAPI" : $"FreeLLMAPI — {title}";
    }

    /// <summary>Small filled circle in the state colour, cached per state.</summary>
    private Bitmap DotImage(ServerState state)
    {
        if (_dotImages.TryGetValue(state, out var cached)) return cached;
        int size = LogicalToDeviceUnits(12);
        var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(StateColors[state]);
            g.FillEllipse(brush, 1, 1, size - 2, size - 2);
        }
        _dotImages[state] = bitmap;
        return bitmap;
    }

    private Icon TrayIconFor(ServerState state)
    {
        if (_trayIcons.TryGetValue(state, out var cached)) return cached;

        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var baseIcon = new Icon(_appIcon, size);
            g.DrawIcon(baseIcon, new Rectangle(Point.Empty, size));
            int d = Math.Max(6, size.Width / 2);
            var dot = new Rectangle(size.Width - d, size.Height - d, d - 1, d - 1);
            using var brush = new SolidBrush(StateColors[state]);
            using var pen = new Pen(Color.White, Math.Max(1f, size.Width / 16f));
            g.FillEllipse(brush, dot);
            g.DrawEllipse(pen, dot);
        }
        IntPtr handle = bitmap.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        DestroyIcon(handle);
        _trayIcons[state] = icon;
        return icon;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    // ───────────────────────────── Dashboard pane ─────────────────────────────

    private async Task InitDashboardAsync()
    {
        try
        {
            await _dashboard.EnsureCoreWebView2Async(_webEnv);
            await PageChrome.ApplyAsync(_dashboard.CoreWebView2);
            TrackZoom(_dashboard, "dashboard");
            var core = _dashboard.CoreWebView2;
            // Not WebHost.Harden: this pane loads the node server's dashboard, not the launcher's
            // panels, so it must not be locked to the WebHost origin or given its session cookie.
            core.Settings.IsStatusBarEnabled = false;
            // The dashboard login: offer to save it (WebView2's own prompt, stored encrypted in this
            // profile) and fill it next time. The panels keep both off (WebHost.Harden).
            core.Settings.IsPasswordAutosaveEnabled = true;
            core.Settings.IsGeneralAutofillEnabled = true;
            core.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
            // Keep this pane on the local dashboard; everything else opens in the real browser.
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            core.NavigationStarting += (_, e) =>
            {
                if (IsLocalDashboardUrl(e.Uri)) return;
                e.Cancel = true;
                OpenExternal(e.Uri);
            };
            core.ProcessFailed += (_, e) => Log($"WebView2 process error: {e.ProcessFailedKind}");
            try { await WatchDashboardNetworkAsync(core); }
            catch (Exception ex) { Log("Network progress unavailable: " + ex.Message); }
            // Keeps autofill from putting a non-login pair (Cloudflare Account ID + token) into Sign in.
            await core.AddScriptToExecuteOnDocumentCreatedAsync(DashboardLoginGuard.Script);
            core.WebMessageReceived += OnDashboardWebMessage;

            _dashboardReady = true;
            WatchDashboardNavigation();
            core.NavigationCompleted += (_, _) =>
            {
                _accountCheckedAt = DateTime.MinValue; // signed in or out on that page: check again on the next health check
                _ = ShowPasswordHintAsync(core);
            };
            UpdateDashboard();
        }
        catch (Exception ex)
        {
            Log("Dashboard failed to load: " + ex.Message);
            _dashboard.Visible = false;
            _webFallback.Text = "Dashboard tidak bisa tampil di sini.\nKlik \"Browser\".";
            _webFallback.Visible = true;
        }
    }

    // "localhost", never 127.0.0.1: the panels' session cookie is scoped to 127.0.0.1.
    private bool IsLocalDashboardUrl(string uri) =>
        uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
        || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
        || IsServedDashboardUrl(uri)
        || IsReleasesUrl(uri);

    /// <summary>FreeLLMAPI's GitHub releases; the version in Maintenance links to its own release there.</summary>
    internal const string ReleasesUrl = "https://github.com/tashfeenahmed/freellmapi/releases";

    /// <summary>
    /// The releases list or one release: the only outside pages the dashboard pane shows. Any
    /// other link on them goes to the real browser, as on the dashboard.
    /// </summary>
    private static bool IsReleasesUrl(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && parsed.Scheme == "https"
        && parsed.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && (parsed.AbsolutePath.TrimEnd('/').Equals("/tashfeenahmed/freellmapi/releases", StringComparison.OrdinalIgnoreCase)
            || parsed.AbsolutePath.StartsWith("/tashfeenahmed/freellmapi/releases/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Shows the GitHub release of the version the checkout is at ("v0.16.28+4" → tag v0.16.28),
    /// or the releases list without one, in the dashboard pane (the browser when the pane isn't there).
    /// </summary>
    private void OpenCurrentRelease()
    {
        string? tag = _upstreamVersion?.Split('+')[0];
        string url = tag is { Length: > 0 } ? $"{ReleasesUrl}/tag/{Uri.EscapeDataString(tag)}" : ReleasesUrl;
        if (!_dashboardReady)
        {
            OpenExternal(url);
            return;
        }
        ShowWindow();
        _dashboard.CoreWebView2.Navigate(url);
        _dashboard.Focus();
    }

    /// <summary>A page the FreeLLMAPI server itself served (not a launcher placeholder).</summary>
    private bool IsServedDashboardUrl(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && parsed.Scheme is "http" or "https"
        && parsed.Port == CurrentPort
        && parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Answers <see cref="DashboardLoginGuard"/>'s request for the account email. Only the
    /// dashboard the server served may ask; it is the same address the server prints with
    /// every password-reset code.
    /// </summary>
    private async void OnDashboardWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (!IsServedDashboardUrl(e.Source)) return;
            string? message;
            try { message = e.TryGetWebMessageAsString(); }
            catch (ArgumentException) { return; } // Not a string message.
            if (message != DashboardLoginGuard.RequestMessage) return;

            string repo = _settings.RepoPath;
            string? email = null;
            if (Locator.IsRepo(repo))
            {
                try { email = await Task.Run(() => FreeLlmDatabase.ReadAccountEmail(repo)); }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
                {
                    Log("Email akun dashboard tidak terbaca: " + ex.Message);
                }
            }

            var core = _dashboard.CoreWebView2;
            if (core == null || !IsServedDashboardUrl(core.Source)) return;
            core.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new { type = DashboardLoginGuard.ReplyType, email }));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or COMException)
        {
            // The pane went away while the database was read.
        }
    }

    private static void OpenExternal(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" or "mailto")
            Shell.Open(parsed.AbsoluteUri);
    }

    private void UpdateDashboard()
    {
        if (!_dashboardReady || _state == null) return;
        var state = _state.Value;

        if (state is ServerState.Running or ServerState.External)
        {
            if (!_showingDashboard)
            {
                _showingDashboard = true;
                _dashboard.CoreWebView2.Navigate(DashboardUrl);
            }
            return;
        }

        _showingDashboard = false;
        _dashboard.CoreWebView2.NavigateToString(state switch
        {
            ServerState.Starting => Placeholder("Starting server …", "Dashboard muncul otomatis begitu server ready.", spinner: true),
            ServerState.Busy => Placeholder(_operation + " …", "Progress bisa dilihat di panel log.", spinner: true),
            ServerState.Crashed => Placeholder("Server crashed", "Cek panel log untuk penyebabnya, lalu klik Start server."),
            _ => Locator.IsRepo(_settings.RepoPath)
                ? Placeholder("Server belum running", "Klik \"Start server\" di panel kanan.")
                : Placeholder("Folder FreeLLMAPI belum di-set", "Buka Settings di panel kanan dan pilih folder hasil clone FreeLLMAPI."),
        });
    }

    private string Placeholder(string title, string message, bool spinner = false)
    {
        string color = ColorTranslator.ToHtml(StateColors[_state ?? ServerState.Stopped]);
        string icon = spinner ? "<div class=\"spin\"></div>" : $"<div class=\"dot\" style=\"background:{color}\"></div>";
        return $$$"""
            <!doctype html><html><head><meta charset="utf-8"><style>
            :root{color-scheme:dark;--fg:#e6edf3;--muted:#8d96a0;--bg:#0d1117}
            html,body{height:100%;margin:0}
            body{display:grid;place-items:center;background:var(--bg);color:var(--fg);font:15px/1.5 "Segoe UI",system-ui,sans-serif}
            .box{text-align:center;max-width:440px;padding:24px}
            h1{font-size:20px;font-weight:600;margin:18px 0 6px}
            p{margin:0;color:var(--muted)}
            .dot{width:16px;height:16px;border-radius:50%;display:inline-block}
            .spin{width:30px;height:30px;border-radius:50%;display:inline-block;border:3px solid rgba(128,128,128,.25);border-top-color:var(--fg);animation:s .9s linear infinite}
            @keyframes s{to{transform:rotate(360deg)}}
            </style></head><body><div class="box">{{{icon}}}<h1>{{{WebUtility.HtmlEncode(title)}}}</h1><p>{{{WebUtility.HtmlEncode(message)}}}</p></div></body></html>
            """;
    }
}
