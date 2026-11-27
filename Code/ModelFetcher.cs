using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace FreeLLMAPI.Launcher.Code;

/// <summary>One model the composer's picker offers. <c>Key</c> is OpenCode's "provider/model".</summary>
internal sealed record CodeModel(
    string Key,
    string ProviderId,
    string ProviderName,
    string Id,
    string Name,
    int? Context,
    bool Vision,
    bool Free,
    bool Router,
    string Health,
    double? Score);

/// <summary>Where the local FreeLLMAPI answers and the unified key it takes.</summary>
internal sealed record FreeLlmEndpoint(string BaseUrl, string Key);

/// <summary>
/// Reads a provider's model list:
/// <list type="bullet">
/// <item>FreeLLMAPI: <c>auto</c>, the named <c>auto:*</c> chains and every model that can serve a request now
///   (<c>/v1/models?ready=true</c>) and takes tools.</item>
/// <item>OpenRouter (as Tambi's ModelCatalog): models that take tools and are free (every price 0, not expired), plus the
///   <c>openrouter/free</c> router; health from each model's provider endpoints, score from the intelligence index.</item>
/// <item>Any other OpenAI-compatible endpoint: its <c>/models</c>, with the context and vision fields it reports.</item>
/// </list>
/// </summary>
internal sealed class ModelFetcher : IDisposable
{
    public const string FreeRouterId = "openrouter/free";
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public ModelFetcher() => _http.DefaultRequestHeaders.UserAgent.ParseAdd("FreeLLMAPI-Launcher/1.0");

    /// <summary>The models of <paramref name="provider"/>; throws <see cref="FetchException"/> with a readable message.</summary>
    public async Task<List<ProviderModel>> FetchAsync(ProviderConfig provider, string baseUrl, string? key)
    {
        try
        {
            return provider.Kind switch
            {
                "freellmapi" => await FreeLlmAsync(baseUrl, key),
                "openrouter" => await OpenRouterAsync(baseUrl, key, provider.FreeOnly),
                _ => await GenericAsync(baseUrl, key),
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new FetchException("Key ditolak (HTTP " + (int)ex.StatusCode + ").");
        }
        catch (HttpRequestException ex)
        {
            throw new FetchException(ex.StatusCode is { } code ? $"HTTP {(int)code} dari {baseUrl}/models" : "Tidak bisa dihubungi: " + ex.Message);
        }
        catch (TaskCanceledException)
        {
            throw new FetchException("Timeout (30 detik).");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FetchException("Jawaban /models tidak terbaca: " + ex.Message);
        }
    }

    private async Task<string> GetAsync(string url, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(key)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<List<ProviderModel>> FreeLlmAsync(string baseUrl, string? key)
    {
        if (string.IsNullOrEmpty(key)) throw new FetchException("FreeLLMAPI belum siap (folder atau unified key belum ada).");
        using var doc = JsonDocument.Parse(await GetAsync(baseUrl + "/models?ready=true", key));
        var models = new List<ProviderModel>();
        foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            string id = Str(m, "id") ?? "";
            if (id == "" || Bool(m, "available") == false) continue;
            bool router = id == "auto" || id.StartsWith("auto:", StringComparison.Ordinal);
            // fusion answers with a panel and a judge (no tool calls); the claude-* slots duplicate auto.
            if (!router && !Strings(m, "supported_parameters").Contains("tools")) continue;
            models.Add(new ProviderModel
            {
                Id = id,
                Name = router ? (id == "auto" ? "Auto router" : "Auto: " + id["auto:".Length..]) : Str(m, "name") ?? id,
                Context = Int(m, "context_length") ?? Int(m, "context_window"),
                Vision = id.Contains("-vl", StringComparison.OrdinalIgnoreCase) || id.Contains("vision", StringComparison.OrdinalIgnoreCase),
                Free = true,
                Router = router,
            });
        }
        return models.OrderBy(m => m.Id == "auto" ? 0 : m.Router ? 1 : 2).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<List<ProviderModel>> OpenRouterAsync(string baseUrl, string? key, bool freeOnly)
    {
        using var doc = JsonDocument.Parse(await GetAsync(baseUrl + "/models", key));
        var models = new List<ProviderModel>();
        foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            string id = Str(m, "id") ?? "";
            if (id == "" || !Strings(m, "supported_parameters").Contains("tools")) continue;
            if (Date(m, "expiration_date") is { } expires && expires < DateTimeOffset.Now) continue;
            bool free = IsFree(m);
            if (!free && freeOnly) continue;
            var arch = m.TryGetProperty("architecture", out var a) ? a : default;
            models.Add(new ProviderModel
            {
                Id = id,
                Name = Str(m, "name") ?? id,
                Context = Int(m, "context_length"),
                Output = m.TryGetProperty("top_provider", out var top) && top.ValueKind == JsonValueKind.Object ? Int(top, "max_completion_tokens") : null,
                Vision = arch.ValueKind == JsonValueKind.Object && Strings(arch, "input_modalities").Contains("image"),
                Free = free,
                Score = m.TryGetProperty("benchmarks", out var b) && b.ValueKind == JsonValueKind.Object
                    && b.TryGetProperty("artificial_analysis", out var aa) && aa.ValueKind == JsonValueKind.Object ? Number(aa, "intelligence_index") : null,
            });
        }

        // Health of each free model's best provider endpoint, a few at a time (paid lists can be long: skip those).
        using var limit = new SemaphoreSlim(6);
        await Task.WhenAll(models.Where(m => m.Free).Select(async model =>
        {
            await limit.WaitAsync();
            try { await LoadHealthAsync(baseUrl, model, key); }
            finally { limit.Release(); }
        }));

        var sorted = models
            .OrderBy(m => m.Free ? 0 : 1)
            .ThenBy(m => m.Health switch { "good" => 0, "fair" => 1, "unknown" => 2, _ => 3 })
            .ThenByDescending(m => m.Score ?? -1)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // The router picks a free model itself, so it has no health of its own. OpenRouter now lists it too: keep only ours.
        sorted.RemoveAll(m => m.Id == FreeRouterId);
        sorted.Add(new ProviderModel { Id = FreeRouterId, Name = "OpenRouter Free (router otomatis)", Context = 200_000, Free = true, Router = true });
        return sorted;
    }

    private async Task LoadHealthAsync(string baseUrl, ProviderModel model, string? key)
    {
        try
        {
            using var doc = JsonDocument.Parse(await GetAsync($"{baseUrl}/models/{model.Id}/endpoints", key));
            if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("endpoints", out var endpoints)) return;
            int? bestStatus = null;
            double? bestUptime = null;
            foreach (var e in endpoints.EnumerateArray())
            {
                if (!e.TryGetProperty("status", out var s) || !s.TryGetInt32(out int status)) continue;
                double? uptime = Number(e, "uptime_last_30m") ?? Number(e, "uptime_last_1d");
                if (bestStatus is null || status > bestStatus || (status == bestStatus && (uptime ?? 0) > (bestUptime ?? 0)))
                {
                    bestStatus = status;
                    bestUptime = uptime;
                }
            }
            model.Uptime = bestUptime is { } u ? Math.Round(u, 1) : null;
            model.Health = bestStatus switch
            {
                null => "unknown",
                < 0 => "poor",
                _ when bestUptime is null => "fair",
                _ when bestUptime >= 95 => "good",
                _ when bestUptime >= 80 => "fair",
                _ => "poor",
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            model.Health = "unknown";
        }
    }

    private async Task<List<ProviderModel>> GenericAsync(string baseUrl, string? key)
    {
        using var doc = JsonDocument.Parse(await GetAsync(baseUrl + "/models", key));
        var root = doc.RootElement;
        var list = root.ValueKind == JsonValueKind.Array ? root : root.TryGetProperty("data", out var d) ? d : root.GetProperty("models");
        var models = new List<ProviderModel>();
        foreach (var m in list.EnumerateArray())
        {
            string id = Str(m, "id") ?? Str(m, "name") ?? "";
            if (id.StartsWith("models/", StringComparison.Ordinal)) id = id["models/".Length..]; // Gemini
            if (id == "") continue;
            string name = Str(m, "display_name") ?? Str(m, "name") ?? id;
            if (name.StartsWith("models/", StringComparison.Ordinal)) name = id;
            var arch = m.TryGetProperty("architecture", out var a) ? a : default;
            bool vision = (arch.ValueKind == JsonValueKind.Object && Strings(arch, "input_modalities").Contains("image"))
                || Strings(m, "input_modalities").Contains("image")
                || id.Contains("vision", StringComparison.OrdinalIgnoreCase) || id.Contains("-vl", StringComparison.OrdinalIgnoreCase);
            models.Add(new ProviderModel
            {
                Id = id,
                Name = name,
                Context = Int(m, "context_length") ?? Int(m, "context_window") ?? Int(m, "max_context_length") ?? Int(m, "max_model_len"),
                Vision = vision,
                Free = m.TryGetProperty("pricing", out _) && IsFree(m),
            });
        }
        return models.DistinctBy(m => m.Id).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>OpenRouter's GET /key: whether the key works and how much free use it has.</summary>
    public async Task<string> DescribeOpenRouterKeyAsync(string baseUrl, string key)
    {
        using var doc = JsonDocument.Parse(await GetAsync(baseUrl + "/key", key));
        var data = doc.RootElement.GetProperty("data");
        bool freeTier = data.TryGetProperty("is_free_tier", out var ft) && ft.ValueKind == JsonValueKind.True;
        return freeTier
            ? "Key OK, free tier: ±50 request/hari untuk model :free (top-up $10 → ±1000/hari)."
            : "Key OK, punya credit: ±1000 request/hari untuk model :free.";
    }

    private static bool IsFree(JsonElement m)
    {
        if (!m.TryGetProperty("pricing", out var pricing) || pricing.ValueKind != JsonValueKind.Object) return false;
        foreach (var price in pricing.EnumerateObject())
        {
            string? text = price.Value.ValueKind == JsonValueKind.String ? price.Value.GetString() : price.Value.GetRawText();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value != 0) return false;
        }
        return true;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)
            ? (int)Math.Min(n, int.MaxValue) : null;

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static HashSet<string> Strings(JsonElement e, string name)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s) set.Add(s);
        return set;
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class FetchException(string message) : Exception(message);
