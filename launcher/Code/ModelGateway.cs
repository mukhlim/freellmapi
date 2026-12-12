using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FreeLLMAPI.Launcher.Code;

/// <summary>What the gateway needs to serve one provider; built fresh for each request.</summary>
internal sealed record GatewayTarget(string Id, string Name, string Kind, string BaseUrl, string? Key, bool NeedsKey,
    IReadOnlyDictionary<string, ProviderModel> Models, IReadOnlyList<string> Fallbacks);

/// <summary>
/// OpenAI-compatible endpoint on 127.0.0.1 that every Code provider goes through: <c>/p/{provider}/v1/...</c> is passed on to
/// that provider with its own key, which never leaves the launcher (OpenCode authenticates with a local token). On the way:
/// <list type="bullet">
/// <item>only models switched on for the provider get through;</item>
/// <item>OpenRouter: a free model gets <c>provider.max_price = 0</c>, so a model that turns paid is refused, never billed,
///   and the fallback list (OpenRouter's <c>models</c>) for when the chosen model is down or rate limited.</item>
/// </list>
/// </summary>
internal sealed class ModelGateway : IAsyncDisposable
{
    private readonly Func<string, GatewayTarget?> _resolve;
    private readonly Func<CodeSettings> _settings;
    private readonly Action<string> _log;
    private readonly HttpClient _http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = Timeout.InfiniteTimeSpan };
    private WebApplication? _app;

    public ModelGateway(Func<string, GatewayTarget?> resolve, Func<CodeSettings> settings, Action<string> log)
    {
        _resolve = resolve;
        _settings = settings;
        _log = log;
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string? Error { get; private set; }
    public bool Running => _app != null;

    public async Task StartAsync()
    {
        int preferred = _settings().GatewayPort;
        int port = PortFree(preferred) ? preferred : 0;
        try
        {
            _app = Build(port);
            await _app.StartAsync();
            Port = new Uri(_app.Urls.Single()).Port;
            Error = null;
            if (port == 0) _log($"Port gateway {preferred} terpakai; gateway pakai port {Port}.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SocketException)
        {
            Error = "Gateway tidak bisa start: " + ex.Message;
            _log(Error);
            if (_app != null) await _app.DisposeAsync();
            _app = null;
        }
    }

    private static bool PortFree(int port)
    {
        if (port is <= 0 or > 65535) return false;
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private WebApplication Build(int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 48 * 1024 * 1024; // Long agent contexts and images.
            kestrel.Listen(IPAddress.Loopback, port);
        });
        var app = builder.Build();
        app.MapGet("/p/{provider}/v1/models", Models);
        app.MapPost("/p/{provider}/v1/chat/completions", ChatAsync);
        return app;
    }

    private bool Authorized(HttpRequest request)
    {
        string header = request.Headers.Authorization.ToString();
        string token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(_settings().GatewayToken));
    }

    private IResult Models(HttpContext context, string provider)
    {
        if (!Authorized(context.Request)) return Results.Json(new { error = new { message = "Token gateway salah." } }, statusCode: 401);
        if (_resolve(provider) is not { } target) return Results.Json(new { error = new { message = $"Provider \"{provider}\" tidak ada." } }, statusCode: 404);
        var data = target.Models.Values.Where(m => m.On).Select(m => new { id = m.Id, @object = "model", owned_by = target.Id, name = m.Name, context_length = m.Context });
        return Results.Json(new { @object = "list", data });
    }

    private async Task ChatAsync(HttpContext context, string provider)
    {
        var request = context.Request;
        var response = context.Response;
        if (!Authorized(request))
        {
            await WriteErrorAsync(response, 401, "Token gateway salah.");
            return;
        }
        if (_resolve(provider) is not { } target)
        {
            await WriteErrorAsync(response, 404, $"Provider \"{provider}\" tidak ada atau di-disable di Code → Settings → Providers.");
            return;
        }
        JsonObject? body;
        try
        {
            body = (await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted)) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            body = null;
        }
        if (body == null)
        {
            await WriteErrorAsync(response, 400, "Body bukan JSON object.");
            return;
        }

        string requested = body["model"]?.GetValue<string>() ?? "";
        string prefix = OpencodeConfig.ProviderId(target.Id) + "/";
        if (requested.StartsWith(prefix, StringComparison.Ordinal)) requested = requested[prefix.Length..];
        if (!target.Models.TryGetValue(requested, out var model) || !model.On)
        {
            await WriteErrorAsync(response, 400, $"Model \"{requested}\" tidak aktif di provider {target.Name} (Code → Settings → Providers).");
            return;
        }
        if (target.NeedsKey && string.IsNullOrEmpty(target.Key))
        {
            await WriteErrorAsync(response, 401, $"Key {target.Name} belum di-set. Buka Code → Settings → Providers.");
            return;
        }

        body["model"] = model.Id;
        if (target.Kind == "openrouter")
        {
            if (model.Free)
            {
                var guard = body["provider"] as JsonObject ?? new JsonObject();
                guard["max_price"] = new JsonObject { ["prompt"] = 0, ["completion"] = 0, ["request"] = 0, ["image"] = 0 };
                body["provider"] = guard;
            }
            if (!model.Router)
            {
                var fallbacks = target.Fallbacks
                    .Where(id => id != model.Id && target.Models.TryGetValue(id, out var other) && !other.Router && (other.Free || !model.Free))
                    .Take(2) // OpenRouter takes at most 3 models in the list.
                    .ToList();
                if (fallbacks.Count > 0) body["models"] = new JsonArray([.. new[] { model.Id }.Concat(fallbacks).Select(id => (JsonNode?)id)]);
            }
        }

        var clock = Stopwatch.StartNew();
        using var upstream = new HttpRequestMessage(HttpMethod.Post, target.BaseUrl + "/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(target.Key)) upstream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Key);
        if (target.Kind == "openrouter")
        {
            upstream.Headers.TryAddWithoutValidation("X-Title", "FreeLLMAPI Launcher");
            upstream.Headers.TryAddWithoutValidation("HTTP-Referer", "http://localhost/freellmapi-launcher");
        }
        string label = $"{target.Name} · {model.Id}";
        try
        {
            using var result = await _http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            response.StatusCode = (int)result.StatusCode;
            if (result.Content.Headers.ContentType is { } type) response.ContentType = type.ToString();
            response.Headers.CacheControl = "no-cache";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var stream = await result.Content.ReadAsStreamAsync(context.RequestAborted);
            byte[] buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
            }
            _log($"{label} → {(int)result.StatusCode} ({clock.ElapsedMilliseconds} ms)");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            _log($"{label} → dibatalkan ({clock.ElapsedMilliseconds} ms)");
        }
        catch (HttpRequestException ex)
        {
            _log($"{label} → gagal: {ex.Message}");
            if (!response.HasStarted) await WriteErrorAsync(response, 502, $"{target.Name} tidak bisa dihubungi: " + ex.Message);
        }
    }

    private static Task WriteErrorAsync(HttpResponse response, int status, string message)
    {
        response.StatusCode = status;
        return response.WriteAsJsonAsync(new { error = new { message, type = status == 401 ? "authentication_error" : "invalid_request_error", code = status } });
    }

    public async ValueTask DisposeAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
        _http.Dispose();
    }
}
