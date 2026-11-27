using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace FreeLLMAPI.Launcher.Code;

/// <summary>
/// The Code pane's API under /api/code, behind WebHost's guard (session cookie, host, origin). The pane never talks to
/// OpenCode itself: /api/code/oc/... is proxied with the server's password, which stays in the launcher.
/// </summary>
internal static class CodeApi
{
    // What the pane may reach on the OpenCode server: its sessions and their files, nothing that changes the server.
    private static readonly string[] AllowedPrefixes =
        ["api/session", "api/permission", "api/vcs", "api/fs/", "api/agent", "api/command", "api/info"];

    public static void Map(RouteGroupBuilder api, CodeService code, MainForm form)
    {
        var group = api.MapGroup("/code");
        group.MapGet("/status", () => code.Status());
        // The native headers' height in screen pixels: the Code pane's top bar scales itself to it (Windows text size and
        // zoom scale the web pane but not the native headers).
        group.MapGet("/shell", () => form.OnUi(() => new ShellMetrics(form.HeaderPixels)));
        group.MapGet("/models", () => code.PickerModels());
        group.MapGet("/session-models", () => code.SessionModels());
        group.MapGet("/providers", () => code.Providers());
        group.MapPost("/providers", (ProviderSaveRequest request) => code.SaveProviderAsync(request));
        group.MapDelete("/providers/{id}", (string id) => code.RemoveProvider(id));
        group.MapPost("/providers/{id}/fetch", async (string id) =>
        {
            bool ok = await code.FetchAsync(id);
            return ok ? OpResult.Success : OpResult.Fail(code.Providers().Providers.FirstOrDefault(p => p.Id == id)?.Error ?? "Fetch gagal.");
        });
        group.MapPost("/providers/{id}/test", (string id) => code.TestProviderAsync(id));
        group.MapPut("/providers/{id}/models", (string id, ModelToggleRequest request) => code.ToggleModels(id, request));
        group.MapPost("/providers/fetch-all", async () =>
        {
            await code.FetchAllAsync();
            return OpResult.Success;
        });
        group.MapPost("/agent/{action}", (string action) => code.AgentAsync(action));
        group.MapPut("/settings", (CodeSettingsRequest request) => code.SaveSettings(request));
        group.MapPost("/project/pick", async () =>
        {
            string? folder = await form.OnUi(() => form.PickProjectFolder(code.FirstProject()));
            return new PathResult(folder == null ? null : code.AddProject(folder));
        });
        group.MapPost("/project/use", (ProjectRequest request) =>
            Directory.Exists(request.Path) ? new PathResult(code.AddProject(request.Path)) : new PathResult(null));
        group.MapPost("/project/forget", (ProjectRequest request) =>
        {
            code.ForgetProject(request.Path);
            return OpResult.Success;
        });
        group.MapPut("/session-model", (SessionModelRequest request) =>
        {
            code.SetSessionModel(request.SessionId, request.Model);
            return OpResult.Success;
        });
        group.MapGet("/prompt-history", () => code.PromptHistory());
        group.MapPost("/prompt-history", (PromptRequest request) => code.AddPrompt(request.Text ?? ""));
        group.MapPost("/open-folder", (ProjectRequest request) =>
        {
            if (!Directory.Exists(request.Path)) return OpResult.Fail("Folder tidak ada.");
            Shell.Open(request.Path);
            return OpResult.Success;
        });
        group.Map("/live", context => LiveAsync(context, code));
        group.Map("/oc/{**path}", (HttpContext context, string path) => ProxyAsync(context, code, path));
    }

    private static async Task ProxyAsync(HttpContext context, CodeService code, string path)
    {
        var response = context.Response;
        if (!AllowedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)) || path.Contains("..", StringComparison.Ordinal))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (code.Agent.State != AgentState.Running)
        {
            response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await response.WriteAsJsonAsync(new { error = "OpenCode belum running." });
            return;
        }
        var request = context.Request;
        // Prompts with pasted code or images are bigger than the panels' settings forms.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 16 * 1024 * 1024;

        using var upstream = code.Agent.Request(new HttpMethod(request.Method), "/" + path + request.QueryString.Value);
        if (request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0)
        {
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer, context.RequestAborted);
            upstream.Content = new ByteArrayContent(buffer.ToArray());
            if (request.ContentType is { } type) upstream.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
        try
        {
            using var reply = await code.Agent.SendAsync(upstream, context.RequestAborted);
            response.StatusCode = (int)reply.StatusCode;
            if (reply.Content.Headers.ContentType is { } contentType) response.ContentType = contentType.ToString();
            await using var stream = await reply.Content.ReadAsStreamAsync(context.RequestAborted);
            await stream.CopyToAsync(response.Body, context.RequestAborted);
        }
        catch (HttpRequestException ex) when (!response.HasStarted)
        {
            response.StatusCode = StatusCodes.Status502BadGateway;
            await response.WriteAsJsonAsync(new { error = "OpenCode tidak menjawab: " + ex.Message });
        }
    }

    private static async Task LiveAsync(HttpContext context, CodeService code)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var watching = WatchCloseAsync(socket, gone);
        try
        {
            await foreach (var message in code.Subscribe(gone.Token))
            {
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptions.Web);
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, gone.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The pane went away.
        }
        finally
        {
            await gone.CancelAsync();
        }
        await watching;
    }

    private static async Task WatchCloseAsync(WebSocket socket, CancellationTokenSource gone)
    {
        byte[] buffer = new byte[256];
        try
        {
            while (!gone.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, gone.Token);
                if (result.MessageType != WebSocketMessageType.Close) continue;
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // Closed or aborted.
        }
        finally
        {
            await gone.CancelAsync();
        }
    }
}

internal sealed record ShellMetrics(int HeaderPx);
