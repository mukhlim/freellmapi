using System.Net;
using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Text;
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
    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; font-src 'self' data:; img-src 'self' data:; " +
        "connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private readonly WebApplication _app;
    private readonly byte[] _token;
    private readonly IReadOnlyDictionary<string, byte[]> _assets = EmbeddedAssets();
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
        MapApi();
        _app.MapGet("/{**path}", Asset);
    }

    public string Token { get; }
    public string Host { get; private set; } = "";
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
        api.MapGet("/events", (CancellationToken aborted) =>
            TypedResults.ServerSentEvents(_events.Subscribe(form.InitialEvents, aborted)));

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
        api.MapPost("/log/clear", () =>
        {
            _events.ClearLog();
            return OpResult.Success;
        });
        // show | dismiss (the tray menu) | exit
        api.MapPost("/window/{command}", (string command) => form.OnUi(() => form.WindowCommand(command)));
    }

    private async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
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
        if (site is not (null or "" or "same-origin" or "none") || site == "none" && !read) return false;
        if (!string.IsNullOrEmpty(origin)) return string.Equals(origin, Origin, StringComparison.Ordinal);
        return read;
    }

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
        if (_assets.TryGetValue(path, out var file))
            return Results.Bytes(file, ContentTypes.TryGetContentType(path, out var type) ? type : "application/octet-stream");
        // Panel routes (/controls, /log, /tray) have no extension; a missing file is a real 404.
        return !Path.HasExtension(path) && _assets.TryGetValue("index.html", out var index)
            ? Results.Bytes(index, "text/html")
            : Results.NotFound();
    }

    /// <summary>The React build, embedded by WebUi.targets as "web/..." resources.</summary>
    private static IReadOnlyDictionary<string, byte[]> EmbeddedAssets()
    {
        var assembly = typeof(WebHost).Assembly;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("web/", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files[name["web/".Length..].Replace('\\', '/')] = copy.ToArray();
        }
        return files;
    }

    public async ValueTask DisposeAsync()
    {
        _events.Close();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
