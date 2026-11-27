using System.Text.Json;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// UI state kept across launches: which control-panel sections are open, the zoom of each group of panes, and the sizes of
/// the right panel and the log pane (in 96-DPI units, so they survive a display-scale change). Kept in
/// %APPDATA%\FreeLLMAPI Launcher\ui-state.json and written at every change — WebView2's own
/// localStorage is flushed lazily and lost when the launcher is killed.
/// </summary>
internal sealed class UiState
{
    private const int MaxSections = 32;
    private const int MaxTitleLength = 64;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FreeLLMAPI Launcher", "ui-state.json");

    private readonly Lock _gate = new();
    private readonly Dictionary<string, bool> _sections;
    private int? _panelWidth;
    private int? _logHeight;
    private readonly Dictionary<string, double> _zoom;
    private int? _dashboardSessionHours;
    private string? _passwordHint;
    private bool _codeShown;

    public UiState()
    {
        var stored = Load();
        _sections = new Dictionary<string, bool>((stored?.Sections ?? []).Take(MaxSections));
        _panelWidth = stored?.PanelWidth;
        _logHeight = stored?.LogHeight;
        _zoom = new Dictionary<string, double>((stored?.Zoom ?? []).Where(z => z.Value is >= MinZoom and <= MaxZoom).Take(MaxSections));
        _dashboardSessionHours = stored?.DashboardSessionHours;
        _passwordHint = stored?.PasswordHint;
        _codeShown = stored?.CodeShown ?? false;
    }

    /// <summary>The Code pane was covering the dashboard at the last exit.</summary>
    public bool CodeShown { get { lock (_gate) return _codeShown; } }

    public void SetCodeShown(bool shown)
    {
        lock (_gate)
        {
            if (_codeShown == shown) return;
            _codeShown = shown;
            Save();
        }
    }

    /// <summary>How long a dashboard sign-in in the window lasts, in hours (null = FreeLLMAPI's own 30 days).</summary>
    public int? DashboardSessionHours { get { lock (_gate) return _dashboardSessionHours; } }

    /// <summary>Your own reminder for the dashboard password, shown on its Sign in form in the window (not the password).</summary>
    public string? PasswordHint { get { lock (_gate) return _passwordHint; } }

    public void SetDashboardSessionHours(int? hours)
    {
        lock (_gate)
        {
            if (_dashboardSessionHours == hours) return;
            _dashboardSessionHours = hours;
            Save();
        }
    }

    public void SetPasswordHint(string? hint)
    {
        lock (_gate)
        {
            if (_passwordHint == hint) return;
            _passwordHint = hint;
            Save();
        }
    }

    public const double MinZoom = 0.25, MaxZoom = 5;

    /// <summary>The zoom of a group of panes (dashboard, controls, log); null when never changed (100%).</summary>
    public double? Zoom(string group)
    {
        lock (_gate) return _zoom.TryGetValue(group, out double z) ? z : null;
    }

    public void SetZoom(string group, double zoom)
    {
        if (zoom is < MinZoom or > MaxZoom || string.IsNullOrWhiteSpace(group) || group.Length > MaxTitleLength) return;
        zoom = Math.Round(zoom, 3);
        lock (_gate)
        {
            if (_zoom.TryGetValue(group, out double current) && current == zoom) return;
            if (!_zoom.ContainsKey(group) && _zoom.Count >= MaxSections) return;
            _zoom[group] = zoom;
            Save();
        }
    }

    public int? PanelWidth { get { lock (_gate) return _panelWidth; } }
    public int? LogHeight { get { lock (_gate) return _logHeight; } }

    public void SetPanelWidth(int width) => SetSize(ref _panelWidth, width);
    public void SetLogHeight(int height) => SetSize(ref _logHeight, height);

    private void SetSize(ref int? field, int value)
    {
        if (value is < 50 or > 4000) return;
        lock (_gate)
        {
            if (field == value) return;
            field = value;
            Save();
        }
    }

    public Dictionary<string, bool> Sections()
    {
        lock (_gate) return new Dictionary<string, bool>(_sections);
    }

    public void SetSection(string title, bool open)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength) throw new ArgumentException("Invalid section title.");
        lock (_gate)
        {
            if (_sections.TryGetValue(title, out bool current) && current == open) return;
            if (!_sections.ContainsKey(title) && _sections.Count >= MaxSections) return;
            _sections[title] = open;
            Save();
        }
    }

    private static Stored? Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null; // Unreadable: defaults again.
        }
    }

    // Write-then-rename, so a crash mid-write never leaves a torn file.
    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(_sections, _panelWidth, _logHeight, _zoom, _dashboardSessionHours, _passwordHint, _codeShown), Json));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not worth failing the click over; the state is still right for this session.
        }
    }

    private sealed record Stored(Dictionary<string, bool>? Sections, int? PanelWidth, int? LogHeight, Dictionary<string, double>? Zoom = null,
        int? DashboardSessionHours = null, string? PasswordHint = null, bool CodeShown = false);
}
