using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreeLLMAPI.Launcher.Code;

/// <summary>
/// The OpenCode config the launcher's own OpenCode server runs with (OPENCODE_CONFIG): one provider per enabled provider
/// of the Code settings, each pointing at the launcher's gateway, with the models switched on. The only secret it names is
/// the gateway's local token, as an environment variable that only that server process gets. The user's own OpenCode
/// configs still load; the "lt-" provider ids keep them apart.
/// </summary>
internal static class OpencodeConfig
{
    public const string GatewayKeyVariable = "LT_GATEWAY_KEY";
    private const string Prefix = "lt-";

    public static string FilePath => Path.Combine(CodeSettings.Dir, "opencode", "opencode.json");

    public static string ProviderId(string providerId) => Prefix + providerId;

    public static string? FromOpencodeId(string opencodeProvider) =>
        opencodeProvider.StartsWith(Prefix, StringComparison.Ordinal) ? opencodeProvider[Prefix.Length..] : null;

    public static string Build(IEnumerable<ProviderConfig> providers, string gatewayBase, string defaultModel)
    {
        var list = new JsonObject();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in providers.Where(p => p.Enabled))
        {
            var models = new JsonObject();
            foreach (var model in provider.Models.Where(m => m.On))
            {
                int context = model.Context is > 0 ? model.Context.Value : 128_000;
                int output = model.Output is > 0 ? Math.Min(model.Output.Value, 65_536) : Math.Clamp(context / 4, 4096, 32_768);
                var input = new JsonArray("text");
                if (model.Vision) input.Add("image");
                models[model.Id] = new JsonObject
                {
                    ["modelID"] = model.Id,
                    ["name"] = model.Name,
                    ["capabilities"] = new JsonObject { ["tools"] = true, ["input"] = input, ["output"] = new JsonArray("text") },
                    ["limit"] = new JsonObject { ["context"] = context, ["output"] = output },
                };
                keys.Add(ProviderId(provider.Id) + "/" + model.Id);
            }
            if (models.Count == 0) continue;
            list[ProviderId(provider.Id)] = new JsonObject
            {
                ["name"] = provider.Name,
                ["package"] = "@opencode/ai/providers/openai-compatible",
                ["settings"] = new JsonObject
                {
                    ["baseURL"] = $"{gatewayBase}/p/{provider.Id}/v1",
                    ["apiKey"] = "{env:" + GatewayKeyVariable + "}",
                },
                ["models"] = models,
            };
        }
        var root = new JsonObject { ["$schema"] = "https://opencode.ai/config.json", ["providers"] = list };
        if (keys.Contains(defaultModel)) root["model"] = defaultModel;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Writes the file when its content changed. True when it did.</summary>
    public static bool Write(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        if (File.Exists(FilePath) && File.ReadAllText(FilePath) == json) return false;
        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, FilePath, overwrite: true);
        return true;
    }
}
