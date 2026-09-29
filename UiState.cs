using System.Text.Json;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// UI state kept across launches: which control-panel sections are open, and the sizes of the
/// right panel and the log pane (in 96-DPI units, so they survive a display-scale change). Kept in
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

    public UiState()
    {
        var stored = Load();
        _sections = new Dictionary<string, bool>((stored?.Sections ?? []).Take(MaxSections));
        _panelWidth = stored?.PanelWidth;
        _logHeight = stored?.LogHeight;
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
        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength) throw new ArgumentException("Judul seksi tidak valid.");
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
            File.WriteAllText(temp, JsonSerializer.Serialize(new Stored(_sections, _panelWidth, _logHeight), Json));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not worth failing the click over; the state is still right for this session.
        }
    }

    private sealed record Stored(Dictionary<string, bool>? Sections, int? PanelWidth, int? LogHeight);
}
