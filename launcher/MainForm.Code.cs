using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using FreeLLMAPI.Launcher.Code;
using Krypton.Toolkit;
using Microsoft.Web.WebView2.WinForms;

namespace FreeLLMAPI.Launcher;

// The Code pane: an OpenCode agent with models from FreeLLMAPI and OpenRouter Free (Code/). It takes the content area in
// place of the dashboard; the title-bar button switches between the two.
internal sealed partial class MainForm
{
    private readonly WebView2 _codeView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black, Visible = false };
    private readonly ButtonSpecAny _codeButton = new() { Edge = PaletteRelativeEdgeAlign.Far, Enabled = ButtonEnabled.True, UniqueName = "code" };
    private Bitmap? _codeOnIcon, _codeOffIcon;
    private Task? _codeInit;
    private CodeService? _codeService;

    internal CodeService Code => _codeService ??= new CodeService(FreeLlmForCode, message => _events.Log(message));

    /// <summary>Where the local FreeLLMAPI answers and its unified key; null while either is missing. Called off the UI thread.</summary>
    private FreeLlmEndpoint? FreeLlmForCode()
    {
        string repo = _settings.RepoPath;
        if (!Locator.IsRepo(repo)) return null;
        string? key;
        try { key = FreeLlmDatabase.ReadUnifiedKey(repo); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException) { key = null; }
        return string.IsNullOrEmpty(key) ? null : new FreeLlmEndpoint($"http://127.0.0.1:{Volatile.Read(ref _codePort)}/v1", key);
    }

    // CurrentPort reads UI state; the catalog asks from the thread pool, so the port is mirrored here on each health check.
    private int _codePort = 3001;

    private void SyncCodePort() => Volatile.Write(ref _codePort, CurrentPort);

    private void BuildCodeButton()
    {
        _contentSplit.Panel1.Controls.Add(_codeView);
        _codeButton.Click += async (_, _) => await ShowCodeAsync(!_codeView.Visible);
        UpdateCodeButton();
    }

    private void UpdateCodeButton()
    {
        _codeOnIcon ??= CodeIcon(on: true);
        _codeOffIcon ??= CodeIcon(on: false);
        _codeButton.Image = _codeView.Visible ? _codeOnIcon : _codeOffIcon;
        _codeButton.ToolTipTitle = _codeView.Visible ? "Back to the dashboard" : "Code";
        _codeButton.ToolTipBody = _codeView.Visible
            ? "Show the FreeLLMAPI dashboard again. OpenCode keeps running."
            : "Coding agent (OpenCode) with models from FreeLLMAPI and OpenRouter Free.";
    }

    private async Task ShowCodeAsync(bool shown)
    {
        // Both fill the content area; the Code pane covers the dashboard (or its fallback label) while it shows.
        // The dashboard's address bar belongs to the dashboard: hide it with the dashboard.
        _codeView.Visible = shown;
        if (_navBar != null) _navBar.Visible = !shown;
        if (shown) _codeView.BringToFront();
        UpdateCodeButton();
        _ui.SetCodeShown(shown);
        if (!shown || _webEnv == null) return;
        _codeView.BringToFront();
        _codeView.Focus();
        try
        {
            await (_codeInit ??= InitPanelAsync(_codeView, "/code"));
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException)
        {
            _codeInit = null;
            Log("The Code pane could not be created: " + ex.Message);
        }
        _ = Code.EnsureAgentAsync();
    }

    /// <summary>The panes have loaded: reopen the Code pane when it was showing at the last exit.</summary>
    private async Task RestoreCodeAsync()
    {
        if (_ui.CodeShown) await ShowCodeAsync(true);
    }

    private bool _pickingProject;

    /// <summary>
    /// The folder picker; null when cancelled or when one is already open (a second click is dispatched inside the first
    /// dialog's modal loop and would otherwise stack another dialog on top).
    /// </summary>
    internal string? PickProjectFolder(string? initial)
    {
        if (_pickingProject) return null;
        _pickingProject = true;
        try { return ShowProjectPicker(initial); }
        finally { _pickingProject = false; }
    }

    private string? ShowProjectPicker(string? initial)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Pilih folder project untuk OpenCode.",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(initial) ? initial : "",
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    /// <summary>"&lt;/&gt;": accent blue while the Code pane shows, the title-bar ink while it does not.</summary>
    private Bitmap CodeIcon(bool on)
    {
        int size = LogicalToDeviceUnits(16);
        var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = size, w = Math.Max(1.4f, size / 9f);
        using var pen = new Pen(on ? Color.FromArgb(0x4B, 0x8D, 0xF8) : Theme.PanelText, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(pen, [new PointF(s * .32f, s * .26f), new PointF(s * .08f, s * .5f), new PointF(s * .32f, s * .74f)]);
        g.DrawLines(pen, [new PointF(s * .68f, s * .26f), new PointF(s * .92f, s * .5f), new PointF(s * .68f, s * .74f)]);
        g.DrawLine(pen, s * .58f, s * .16f, s * .42f, s * .84f);
        return bitmap;
    }

    private void DisposeCodeIcons()
    {
        _codeButton.Image = null;
        _codeOnIcon?.Dispose();
        _codeOffIcon?.Dispose();
    }
}
