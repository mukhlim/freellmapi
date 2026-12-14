using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// Serves the React panels (control panel, log, tray menu) and their API to this app's
/// WebView2s only. The API can stop the server and run git/npm, so every request must
/// carry the per-launch session cookie, address the exact loopback host (DNS rebinding),
/// and come from this origin (other local pages and processes). Kestrel listens on
/// 127.0.0.1 with a random port.
/// </summary>
internal sealed class WebHost : IAsyncDisposable
{
    private static string Csp(string host) =>
        "default-src 'self'; script-src 'self'; style-src 'self'; font-src 'self' data:; img-src 'self' data:; " +
        $"connect-src 'self' ws://{host}; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private string _csp = Csp("127.0.0.1");

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private readonly WebApplication _app;
    private readonly byte[] _token;
    private readonly string _assetRoot;
    private readonly MainForm _form;
    private readonly EventHub _events;
    private readonly UiState _ui;

    public WebHost(MainForm form, EventHub events, UiState ui)
    {
        _form = form;
        _events = events;
        _ui = ui;
        Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _token = Encoding.ASCII.GetBytes(Token);

        // React panels are served as static files next to the launcher exe (<exe>/ui/dist/),
        // not embedded into the single-file assembly. AppContext.BaseDirectory is the
        // single-file extraction folder, so use the real exe's directory instead.
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        _assetRoot = Path.Combine(exeDir, "ui", "dist");

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(2));
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024; // Settings forms only.
            kestrel.Listen(IPAddress.Loopback, 0);
        });
        _app = builder.Build();
        _app.Use(GuardAsync);
        _app.Use(ErrorsAsync);
        _app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        MapApi();
        _app.MapGet("/{**path}", Asset);
    }

    public string Token { get; }
    public string Host { get; private set; } = "";
    public int Port => Host.Length > 0 ? int.Parse(Host.AsSpan(Host.LastIndexOf(':') + 1)) : 0;
    public string Origin => "http://" + Host;

    // Cookies ignore ports and every WebView2 here shares one profile, so the cookie is named
    // after the port. It is scoped to 127.0.0.1: the FreeLLMAPI dashboard is loaded from
    // "localhost", a different cookie host and a different site, so it never receives it.
    public string CookieName { get; private set; } = "";

    public async Task StartAsync()
    {
        await _app.StartAsync();
        int port = new Uri(_app.Urls.Single()).Port;
        Host = "127.0.0.1:" + port;
        CookieName = "freellmapi_launcher_" + port;
        _csp = Csp(Host);
    }

    public bool Owns(string uri) => Host != "" && uri.StartsWith(Origin + "/", StringComparison.Ordinal);

    /// <summary>
    /// Locks a panel's WebView2 to this host: no dev tools, context menus, accelerators, web
    /// messages, host objects, downloads, permissions or navigation elsewhere; then gives it
    /// the session cookie (HttpOnly, invisible to page scripts, never persisted).
    /// </summary>
    public void Harden(CoreWebView2 core)
    {
        var settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        core.NavigationStarting += (_, e) => e.Cancel = !Owns(e.Uri);
        core.FrameNavigationStarting += (_, e) => e.Cancel = !Owns(e.Uri);
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) =>
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
        };
        var session = core.CookieManager.CreateCookie(CookieName, Token, "127.0.0.1", "/");
        session.IsHttpOnly = true;
        session.SameSite = CoreWebView2CookieSameSiteKind.Strict;
        core.CookieManager.AddOrUpdateCookie(session);
    }

    private void MapApi()
    {
        var form = _form;
        var api = _app.MapGroup("/api");

        api.MapGet("/state", () => form.OnUi(form.BuildState));
        // WebSockets leave HTTP connections free for actions across all six panel pages.
        api.Map("/live", LiveAsync);

        api.MapPost("/server/{action}", (string action) => form.OnUiAsync(() => action switch
        {
            "start" => form.StartServerAsync(),
            "stop" => form.StopServerAsync(),
            "restart" => form.RestartServerAsync(),
            "toggle" => form.ToggleServerAsync(),
            _ => Task.FromResult(OpResult.Fail("Unknown action.")),
        }));

        // Both ask for elevation and run as an operation; "install" also updates an installed service.
        api.MapPost("/service/{action}", (string action) => form.OnUi(() => action switch
        {
            "install" => form.StartServiceInstall(),
            "uninstall" => form.StartServiceUninstall(),
            _ => OpResult.Fail("Unknown action."),
        }));

        api.MapPost("/maintenance/install-build",(InstallRequest request) => form.OnUi(() => form.StartInstallBuild(request.StartAfter)));
        api.MapPost("/update/check", () => form.OnUiAsync(form.CheckUpdateAsync));
        api.MapPost("/update/apply", () => form.OnUi(form.StartUpdate));

        // Only the panels can call this (session cookie); the tray page never asks for it.
        api.MapGet("/unified-key", () => form.OnUi(form.UnifiedKey));

        api.MapGet("/settings", () => form.OnUi(form.GetSettings));
        api.MapPut("/settings", (SettingsDto settings) => form.OnUiAsync(() => form.SaveSettingsAsync(settings)));
        // node --version can take a moment; it needs no UI state.
        api.MapGet("/settings/node-info", (string? path) => Task.Run(() => MainForm.NodeInfo(path ?? "")));

        api.MapPost("/pick/folder", (BrowseRequest request) => form.OnUi(() => new PathResult(form.PickFolder(request.Initial))));
        api.MapPost("/pick/node", () => form.OnUi(() => new PathResult(form.PickNode())));
        api.MapPost("/shortcut", () => form.OnUi(form.CreateShortcut));
        api.MapPost("/open/{target}", (string target) => form.OnUi(() => form.Open(target)));

        api.MapPost("/dashboard/reload", () => form.OnUi(form.ReloadDashboard));
        api.MapPost("/log/visible", (VisibleRequest request) => form.OnUi(() => form.ShowLog(request.Visible)));
        // Which control-panel sections are open (ui.tsx Section); thread-safe, no UI thread needed.
        api.MapGet("/ui/sections", () => _ui.Sections());
        api.MapPost("/ui/sections", (SectionState section) =>
        {
            _ui.SetSection(section.Title, section.Open);
            return OpResult.Success;
        });
        // The Sign-in section: how long a dashboard sign-in lasts in the window, and the password hint on its Sign in form.
        api.MapGet("/ui/dashboard-session", () => form.OnUi(form.DashboardSessionChoice));
        api.MapPut("/ui/dashboard-session", (SessionRequest request) => form.OnUi(() => form.SetDashboardSession(request.Hours)));
        api.MapPut("/ui/password-hint", (HintRequest request) => form.OnUi(() => form.SetPasswordHint(request.Hint)));
        api.MapPost("/log/clear", () =>
        {
            _events.ClearLog();
            return OpResult.Success;
        });
        // show | dismiss (the tray menu) | exit | change-password (the Sign-in section)
        api.MapPost("/window/{command}", (string command) => form.OnUi(() => form.WindowCommand(command)));

        Code.CodeApi.Map(api, form.Code, form);
    }

    private async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = _csp;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        if (Host == "" || !string.Equals(request.Host.Value, Host, StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (!HasSession(request))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (!FromOwnPage(request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(context);
    }

    private bool HasSession(HttpRequest request) =>
        request.Cookies.TryGetValue(CookieName, out string? value)
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(value ?? ""), _token);

    // A panel's first load reports Sec-Fetch-Site "none"; the page's own requests report
    // "same-origin". Only a navigation (GET/HEAD) may say "none": no page POSTs that way.
    private bool FromOwnPage(HttpRequest request)
    {
        string? site = request.Headers["Sec-Fetch-Site"];
        string? origin = request.Headers.Origin;
        bool read = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        // Browser WebSocket handshakes carry Origin; Sec-Fetch-Site for ws: varies by browser.
        if (read && string.Equals(request.Headers.Upgrade, "websocket", StringComparison.OrdinalIgnoreCase))
            return string.Equals(origin, Origin, StringComparison.Ordinal);
        if (site is not (null or "" or "same-origin" or "none") || site == "none" && !read) return false;
        if (!string.IsNullOrEmpty(origin)) return string.Equals(origin, Origin, StringComparison.Ordinal);
        return read;
    }

    private async Task LiveAsync(HttpContext context)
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
            await foreach (var item in _events.Subscribe(_form.InitialEvents, gone.Token))
            {
                byte[] message = JsonSerializer.SerializeToUtf8Bytes(new LiveMessage(item.EventType, item.Data), JsonSerializerOptions.Web);
                await socket.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, gone.Token);
            }
            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "closing", CancellationToken.None);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The page disconnected.
        }
        finally
        {
            await gone.CancelAsync();
        }
        await watching;
    }

    // The client sends no messages; receiving lets us notice it closing or disappearing.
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

    private sealed record LiveMessage(string Type, object Data);

    private static async Task ErrorsAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (Exception error) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = error is BadHttpRequestException ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new { error = error.Message });
        }
    }

    private IResult Asset(string? path)
    {
        path = string.IsNullOrEmpty(path) ? "index.html" : path;
        if (path.StartsWith("api/", StringComparison.Ordinal)) return Results.NotFound();
        var filePath = Path.Combine(_assetRoot, path);
        if (!File.Exists(filePath))
        {
            // Panel routes (/controls/<tab>, /log/<page>, /tray) have no extension;
            // fall back to index.html so client-side routing works.
            if (!Path.HasExtension(path) && File.Exists(Path.Combine(_assetRoot, "index.html")))
                filePath = Path.Combine(_assetRoot, "index.html");
            else
                return Results.NotFound();
        }
        var bytes = File.ReadAllBytes(filePath);
        // Content type from the file actually served: a panel route falls back to index.html,
        // which must be text/html, not octet-stream.
        return Results.Bytes(bytes, ContentTypes.TryGetContentType(filePath, out var type) ? type : "application/octet-stream");
    }

    public async ValueTask DisposeAsync()
    {
        _events.Close();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
