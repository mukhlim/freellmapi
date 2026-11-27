namespace FreeLLMAPI.Launcher.Code;

/// <summary>A known OpenAI-compatible endpoint, listed under "Not configured" until it gets a key (or, local, is added).</summary>
internal sealed record ProviderPreset(string Id, string Name, string BaseUrl, string? KeysUrl, string Note);

internal static class ProviderPresets
{
    public static readonly ProviderPreset[] All =
    [
        new("groq", "Groq", "https://api.groq.com/openai/v1", "https://console.groq.com/keys", "Free tier dengan rate limit per menit."),
        new("cerebras", "Cerebras", "https://api.cerebras.ai/v1", "https://cloud.cerebras.ai", "Free tier, sangat cepat."),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "https://aistudio.google.com/apikey", "Endpoint OpenAI-compatible Gemini; free tier di AI Studio."),
        new("mistral", "Mistral", "https://api.mistral.ai/v1", "https://console.mistral.ai/api-keys", "Free tier (Experiment plan)."),
        new("nvidia", "NVIDIA NIM", "https://integrate.api.nvidia.com/v1", "https://build.nvidia.com", "Credit gratis untuk model di build.nvidia.com."),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "https://platform.deepseek.com/api_keys", "Berbayar, murah."),
        new("together", "Together AI", "https://api.together.xyz/v1", "https://api.together.ai/settings/api-keys", "Beberapa model gratis."),
        new("chutes", "Chutes", "https://llm.chutes.ai/v1", "https://chutes.ai", "Beberapa model gratis."),
        new("ollama", "Ollama (lokal)", "http://127.0.0.1:11434/v1", null, "Model lokal; tanpa key."),
        new("lmstudio", "LM Studio (lokal)", "http://127.0.0.1:1234/v1", null, "Model lokal; tanpa key."),
    ];

    public static ProviderPreset? Find(string id) => All.FirstOrDefault(p => p.Id == id);
}
