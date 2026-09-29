using System.Text.Json;
using System.Text.Json.Serialization;

namespace FreeLLMAPI.Launcher;

internal sealed class LauncherSettings
{
    public string RepoPath { get; set; } = "";
    /// <summary>Full path to node.exe. Empty means "find it on PATH".</summary>
    public string NodePath { get; set; } = "";
    public int Port { get; set; } = 3001;
    public bool AllowLan { get; set; }
    public bool AutoStartServer { get; set; } = true;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FreeLLMAPI Launcher");

    private static string SettingsFile => Path.Combine(SettingsDir, "settings.json");

    [JsonIgnore]
    public string Host => AllowLan ? "0.0.0.0" : "127.0.0.1";

    public static LauncherSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(SettingsFile));
                if (loaded != null) return loaded;
            }
        }
        catch (Exception) { /* Corrupt file: fall back to defaults. */ }

        // First run: find the checkout this launcher lives in and adopt its PORT.
        var settings = new LauncherSettings();
        var repo = Locator.FindRepoFrom(AppContext.BaseDirectory);
        if (repo != null)
        {
            settings.RepoPath = repo;
            if (EnvFile.ReadPort(repo) is int port) settings.Port = port;
        }
        return settings;
    }

    public void Save()
    {
        Directory.CreateDirectory(SettingsDir);
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(this, JsonOptions));
    }
}
