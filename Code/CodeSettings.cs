using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FreeLLMAPI.Launcher.Code;

/// <summary>One model of a provider, as fetched from its /models, and whether the Code pane offers it.</summary>
internal sealed class ProviderModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int? Context { get; set; }
    public int? Output { get; set; }
    public bool Vision { get; set; }
    public bool Free { get; set; }
    /// <summary>Picks a model itself (FreeLLMAPI auto, openrouter/free).</summary>
    public bool Router { get; set; }
    /// <summary>good / fair / poor / unknown (OpenRouter: best provider endpoint's status and uptime).</summary>
    public string Health { get; set; } = "unknown";
    public double? Uptime { get; set; }
    public double? Score { get; set; }
    /// <summary>Offered in the composer's picker and written to OpenCode's config.</summary>
    public bool On { get; set; }
}

/// <summary>
/// A model source. <c>Kind</c>: "freellmapi" (the local server, unified key read from its database), "openrouter" (the
/// user's key; free models with a never-pay guard) or "openai" (any OpenAI-compatible endpoint). Keys are DPAPI-encrypted.
/// </summary>
internal sealed class ProviderConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "openai";
    public string BaseUrl { get; set; } = "";
    public string? KeyProtected { get; set; }
    /// <summary>The key's first and last characters, to show which key is saved.</summary>
    public string? KeyHint { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>OpenRouter: only free models (all prices 0), with provider.max_price = 0 on every request.</summary>
    public bool FreeOnly { get; set; } = true;
    public List<ProviderModel> Models { get; set; } = [];
    public DateTimeOffset? FetchedAt { get; set; }
    public string? Error { get; set; }

    [JsonIgnore] public bool HasKey => !string.IsNullOrEmpty(KeyProtected);
    [JsonIgnore] public bool NeedsKey => Kind != "freellmapi" && !IsLocalUrl(BaseUrl);

    public string? Key()
    {
        if (string.IsNullOrEmpty(KeyProtected)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(KeyProtected), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    public void SetKey(string? key)
    {
        key = key?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            KeyProtected = null;
            KeyHint = null;
            return;
        }
        KeyProtected = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
        KeyHint = key.Length <= 10 ? new string('•', key.Length) : key[..5] + "…" + key[^4..];
    }

    public static bool IsLocalUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Settings of the Code pane in %APPDATA%\FreeLLMAPI Launcher\code.json: the providers and their models, the default model,
/// projects, the OpenCode path and the gateway's local token.
/// </summary>
internal sealed class CodeSettings
{
    private static readonly object FileGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FreeLLMAPI Launcher");
    private static string FilePath => Path.Combine(Dir, "code.json");

    public List<ProviderConfig> Providers { get; set; } = [];
    /// <summary>OpenRouter models tried after the chosen one (OpenRouter's "models" fallback list).</summary>
    public List<string> FallbackModels { get; set; } = [];
    /// <summary>Model a new session starts with, "provider/model" as OpenCode names it.</summary>
    public string DefaultModel { get; set; } = OpencodeConfig.ProviderId("freellmapi") + "/auto";
    /// <summary>Project folders, most recent first.</summary>
    public List<string> Projects { get; set; } = [];
    /// <summary>OpenCode v2 executable; empty = find it (Bun's global install, then PATH).</summary>
    public string OpencodePath { get; set; } = "";
    /// <summary>Preferred gateway port; another free port is used when it is taken.</summary>
    public int GatewayPort { get; set; } = 3002;
    /// <summary>Bearer token OpenCode sends to the gateway; local only, generated once.</summary>
    public string GatewayToken { get; set; } = "";
    /// <summary>Permission mode a new session starts with: ask, auto (asks only for extremely dangerous commands) or bypass.</summary>
    public string PermissionMode { get; set; } = "auto";
    /// <summary>Last model chosen per session id, so a session reopens on its model.</summary>
    public Dictionary<string, string> SessionModels { get; set; } = [];
    /// <summary>Prompts the user sent from the composer, most recent first (recalled with arrow up/down).</summary>
    public List<string> PromptHistory { get; set; } = [];

    public ProviderConfig? Provider(string id) => Providers.FirstOrDefault(p => p.Id == id);

    public static CodeSettings Load()
    {
        CodeSettings? settings = null;
        try
        {
            if (File.Exists(FilePath)) settings = JsonSerializer.Deserialize<CodeSettings>(File.ReadAllText(FilePath));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Corrupt or unreadable: start from defaults.
        }
        settings ??= new CodeSettings();
        bool changed = false;
        if (string.IsNullOrEmpty(settings.GatewayToken))
        {
            settings.GatewayToken = "ltg_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            changed = true;
        }
        // The two sources every install starts with; they can be disabled, not removed.
        if (settings.Provider("freellmapi") == null)
        {
            settings.Providers.Insert(0, new ProviderConfig { Id = "freellmapi", Name = "FreeLLMAPI", Kind = "freellmapi", BaseUrl = "http://127.0.0.1:3001/v1" });
            changed = true;
        }
        if (settings.Provider("openrouter") == null)
        {
            settings.Providers.Insert(1, new ProviderConfig { Id = "openrouter", Name = "OpenRouter Free", Kind = "openrouter", BaseUrl = "https://openrouter.ai/api/v1" });
            changed = true;
        }
        if (changed) settings.Save();
        return settings;
    }

    public void Save()
    {
        lock (FileGate)
        {
            Directory.CreateDirectory(Dir);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, FilePath, overwrite: true);
        }
    }

    public void TouchProject(string folder)
    {
        Projects.RemoveAll(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
        Projects.Insert(0, folder);
        if (Projects.Count > 20) Projects.RemoveRange(20, Projects.Count - 20);
    }
}
