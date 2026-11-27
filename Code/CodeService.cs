using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace FreeLLMAPI.Launcher.Code;

internal sealed record CodeStatusDto(
    string Agent,
    string? AgentError,
    string? AgentVersion,
    string? AgentExe,
    bool GatewayRunning,
    int GatewayPort,
    string? GatewayError,
    bool Fetching,
    int Revision,
    int Connected,
    int ModelsOn,
    int ModelsOff,
    string DefaultModel,
    string[] FallbackModels,
    string[] Projects,
    string OpencodePath,
    string[] BusySessions,
    string PermissionMode);

internal sealed record ProviderDto(
    string Id, string Name, string Kind, string BaseUrl, string? KeyHint, bool HasKey, bool NeedsKey, bool Enabled, bool FreeOnly,
    bool Connected, bool Fetching, string? Error, DateTimeOffset? FetchedAt, int OnCount, bool Removable, string? KeysUrl, string? Note,
    List<ProviderModel> Models);

internal sealed record ProvidersDto(List<ProviderDto> Providers);

/// <summary>Add (Id null) or edit a provider. Key: null keeps the saved one; ClearKey removes it.</summary>
internal sealed record ProviderSaveRequest(string? Id, string? Name, string? BaseUrl, string? Key, bool? ClearKey, bool? Enabled, bool? FreeOnly);

/// <summary>Switch models on or off: the listed ids, or every model ("on", "off", "invert"), optionally limited to <c>Ids</c>.</summary>
internal sealed record ModelToggleRequest(string[]? On, string[]? Off, string? All, string[]? Ids);

internal sealed record CodeSettingsRequest(string[]? FallbackModels, string? DefaultModel, string? OpencodePath, string? PermissionMode);

internal sealed record ProjectRequest(string Path);

internal sealed record SessionModelRequest(string SessionId, string Model);

internal sealed record PromptRequest(string Text);

/// <summary>One message to the Code pane's live socket: "status" (CodeStatusDto) or "oc" (an OpenCode event).</summary>
internal sealed record CodeLiveMessage(string Type, object Data);

/// <summary>
/// Everything behind the Code pane: the providers and their models, the gateway every provider goes through, and the
/// OpenCode server. It holds one event stream from OpenCode, fans it out to every open Code pane, and tracks which sessions
/// are busy so a config reload waits for them.
/// </summary>
internal sealed class CodeService : IAsyncDisposable
{
    private static readonly string[] BuiltIn = ["freellmapi", "openrouter"];

    private readonly Func<FreeLlmEndpoint?> _freeLlm;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Channel<CodeLiveMessage>, byte> _subscribers = new();
    private readonly ConcurrentDictionary<string, byte> _busy = new();
    private readonly ConcurrentDictionary<string, byte> _fetching = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ModelFetcher _fetcher = new();
    private readonly CodeSettings _settings;
    private Task? _eventLoop;
    private bool _reloadPending;
    private int _statusQueued;
    private int _revision;

    public CodeService(Func<FreeLlmEndpoint?> freeLlm, Action<string> log)
    {
        _freeLlm = freeLlm;
        _log = log;
        _settings = CodeSettings.Load();
        Gateway = new ModelGateway(Resolve, () => _settings, message => log("[gateway] " + message));
        Agent = new OpencodeHost(message => log("[opencode] " + message));
        Agent.Changed += () =>
        {
            if (Agent.State == AgentState.Running) EnsureEventLoop();
            else _busy.Clear();
            QueueStatus();
        };
    }

    public ModelGateway Gateway { get; }
    public OpencodeHost Agent { get; }

    public async Task StartAsync()
    {
        await Gateway.StartAsync();
        WriteConfig();
        // Models are fetched only on request: the picker's refresh button, Settings, or saving a provider.
    }

    // ───────────── Providers ─────────────

    private static bool Usable(ProviderConfig p) => p.Enabled && (p.Kind == "freellmapi" || p.HasKey || !p.NeedsKey);

    private (string BaseUrl, string? Key) Endpoint(ProviderConfig provider)
    {
        if (provider.Kind != "freellmapi") return (provider.BaseUrl.TrimEnd('/'), provider.Key());
        var local = _freeLlm();
        return (local?.BaseUrl ?? provider.BaseUrl, local?.Key);
    }

    /// <summary>For the gateway: the provider by id, its endpoint and key, and its models (null when missing or disabled).</summary>
    private GatewayTarget? Resolve(string id)
    {
        ProviderConfig? provider;
        Dictionary<string, ProviderModel> models;
        List<string> fallbacks;
        lock (_gate)
        {
            provider = _settings.Provider(id);
            if (provider is not { Enabled: true }) return null;
            models = provider.Models.DistinctBy(m => m.Id).ToDictionary(m => m.Id);
            fallbacks = [.. _settings.FallbackModels];
        }
        var (baseUrl, key) = Endpoint(provider);
        return new GatewayTarget(provider.Id, provider.Name, provider.Kind, baseUrl, key, provider.NeedsKey || provider.Kind == "freellmapi", models, fallbacks);
    }

    public ProvidersDto Providers()
    {
        lock (_gate)
        {
            return new ProvidersDto(_settings.Providers.Select(ToDto).ToList());
        }
    }

    private ProviderDto ToDto(ProviderConfig p)
    {
        string? keysUrl = p.Kind == "openrouter" ? "https://openrouter.ai/keys" : null;
        string? note = p.Kind switch
        {
            "freellmapi" => "Server FreeLLMAPI lokal; key = unified API key dari database-nya (dibaca otomatis).",
            "openrouter" => "Key OpenRouter sendiri. Free only: hanya model gratis, dan tiap request dikunci max_price = 0 (tidak pernah ditagih).",
            _ => "Provider OpenAI-compatible milik sendiri.",
        };
        bool connected = Usable(p) && p.Error == null && p.Models.Count > 0;
        string baseUrl = p.Kind == "freellmapi" ? Endpoint(p).BaseUrl : p.BaseUrl;
        return new ProviderDto(p.Id, p.Name, p.Kind, baseUrl, p.KeyHint, p.HasKey, p.NeedsKey, p.Enabled, p.FreeOnly, connected,
            _fetching.ContainsKey(p.Id), p.Error, p.FetchedAt, p.Models.Count(m => m.On), !BuiltIn.Contains(p.Id), keysUrl, note,
            p.Models);
    }

    /// <summary>The models switched on, of every enabled provider, for the composer's picker.</summary>
    public List<CodeModel> PickerModels()
    {
        lock (_gate)
        {
            return _settings.Providers.Where(Usable)
                .SelectMany(p => p.Models.Where(m => m.On).Select(m => new CodeModel(
                    OpencodeConfig.ProviderId(p.Id) + "/" + m.Id, p.Id, p.Name, m.Id, m.Name, m.Context, m.Vision, m.Free, m.Router, m.Health, m.Score)))
                .ToList();
        }
    }

    public async Task<OpResult> SaveProviderAsync(ProviderSaveRequest request)
    {
        string id;
        lock (_gate)
        {
            ProviderConfig? provider = request.Id is { Length: > 0 } existing ? _settings.Provider(existing) : null;
            if (request.Id is { Length: > 0 } && provider == null) return OpResult.Fail("Provider tidak ada.");
            if (provider == null)
            {
                string name = (request.Name ?? "").Trim();
                string url = (request.BaseUrl ?? "").Trim().TrimEnd('/');
                if (name.Length == 0) return OpResult.Fail("Nama provider wajib diisi.");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    return OpResult.Fail("Address harus URL http(s), mis. http://127.0.0.1:8317/v1.");
                provider = new ProviderConfig { Id = NewId(name), Name = name, Kind = "openai", BaseUrl = url };
                _settings.Providers.Add(provider);
            }
            else
            {
                if (request.Name is { } name && name.Trim().Length > 0) provider.Name = name.Trim();
                if (request.BaseUrl is { } url && provider.Kind == "openai")
                {
                    url = url.Trim().TrimEnd('/');
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                        return OpResult.Fail("Address harus URL http(s).");
                    if (url != provider.BaseUrl) provider.Error = null;
                    provider.BaseUrl = url;
                }
            }
            if (request.ClearKey == true) provider.SetKey(null);
            else if (!string.IsNullOrWhiteSpace(request.Key) && provider.Kind != "freellmapi") provider.SetKey(request.Key);
            if (request.Enabled is { } enabled) provider.Enabled = enabled;
            if (request.FreeOnly is { } freeOnly) provider.FreeOnly = freeOnly;
            id = provider.Id;
            _settings.Save();
        }
        Changed();
        bool fetched = await FetchAsync(id);
        ProviderConfig? saved;
        lock (_gate) saved = _settings.Provider(id);
        return fetched || saved is not { Enabled: true }
            ? new OpResult(true, Message: id)
            : new OpResult(true, Message: id, Error: saved?.Error);
    }

    private string NewId(string name)
    {
        string slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal)) slug = slug.Replace("--", "-", StringComparison.Ordinal);
        if (slug.Length == 0) slug = "custom";
        if (slug.Length > 24) slug = slug[..24].TrimEnd('-');
        string id = slug;
        for (int n = 2; _settings.Provider(id) != null || BuiltIn.Contains(id); n++) id = $"{slug}-{n}";
        return id;
    }

    public OpResult RemoveProvider(string id)
    {
        if (BuiltIn.Contains(id)) return OpResult.Fail("Provider bawaan tidak bisa dihapus; disable saja.");
        lock (_gate)
        {
            if (_settings.Providers.RemoveAll(p => p.Id == id) == 0) return OpResult.Fail("Provider tidak ada.");
            _settings.Save();
        }
        Changed();
        return OpResult.Success;
    }

    public OpResult ToggleModels(string id, ModelToggleRequest request)
    {
        lock (_gate)
        {
            var provider = _settings.Provider(id);
            if (provider == null) return OpResult.Fail("Provider tidak ada.");
            var scope = request.Ids is { Length: > 0 } ids ? ids.ToHashSet(StringComparer.Ordinal) : null;
            foreach (var model in provider.Models)
            {
                if (request.On?.Contains(model.Id) == true) model.On = true;
                if (request.Off?.Contains(model.Id) == true) model.On = false;
                if (request.All != null && (scope == null || scope.Contains(model.Id)))
                    model.On = request.All switch { "on" => true, "off" => false, "invert" => !model.On, _ => model.On };
            }
            _settings.Save();
        }
        Changed();
        return OpResult.Success;
    }

    public Task FetchAllAsync()
    {
        List<string> ids;
        lock (_gate) ids = _settings.Providers.Where(Usable).Select(p => p.Id).ToList();
        return Task.WhenAll(ids.Select(FetchAsync));
    }

    /// <summary>Fetches a provider's models and merges them: a known model keeps its on/off, a new one gets the default.</summary>
    public async Task<bool> FetchAsync(string id)
    {
        ProviderConfig? provider;
        lock (_gate) provider = _settings.Provider(id);
        if (provider == null || !_fetching.TryAdd(id, 0)) return false;
        QueueStatus();
        try
        {
            var (baseUrl, key) = Endpoint(provider);
            if (provider.NeedsKey && string.IsNullOrEmpty(key)) throw new FetchException("Key belum di-set.");
            // One entry per id: a provider may list the same id twice, and a duplicate would break the merge and the config.
            var models = (await _fetcher.FetchAsync(provider, baseUrl, key)).DistinctBy(m => m.Id).ToList();
            lock (_gate)
            {
                var previous = provider.Models.DistinctBy(m => m.Id).ToDictionary(m => m.Id, m => m.On);
                bool first = previous.Count == 0;
                foreach (var model in models)
                    model.On = previous.TryGetValue(model.Id, out bool on) ? on : DefaultOn(provider, model, models.Count, first);
                provider.Models = models;
                provider.FetchedAt = DateTimeOffset.Now;
                provider.Error = null;
                _settings.Save();
            }
            _log($"[models] {provider.Name}: {models.Count} model, {models.Count(m => m.On)} on.");
            return true;
        }
        catch (FetchException ex)
        {
            lock (_gate)
            {
                provider.Error = ex.Message;
                _settings.Save();
            }
            _log($"[models] {provider.Name}: {ex.Message}");
            return false;
        }
        finally
        {
            _fetching.TryRemove(id, out _);
            Changed();
        }
    }

    private static bool DefaultOn(ProviderConfig provider, ProviderModel model, int total, bool first) => provider.Kind switch
    {
        "freellmapi" => model.Id == "auto",
        "openrouter" => model.Free,
        _ => first && total <= 12,
    };

    public async Task<OpResult> TestProviderAsync(string id)
    {
        ProviderConfig? provider;
        lock (_gate) provider = _settings.Provider(id);
        if (provider == null) return OpResult.Fail("Provider tidak ada.");
        var (baseUrl, key) = Endpoint(provider);
        if (provider.NeedsKey && string.IsNullOrEmpty(key)) return OpResult.Fail("Key belum di-set.");
        try
        {
            if (provider.Kind == "openrouter") return new OpResult(true, Message: await _fetcher.DescribeOpenRouterKeyAsync(baseUrl, key!));
            var models = await _fetcher.FetchAsync(provider, baseUrl, key);
            return new OpResult(true, Message: $"Tersambung: {models.Count} model.");
        }
        catch (Exception ex) when (ex is FetchException or HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return OpResult.Fail(ex.Message);
        }
    }

    /// <summary>Providers or models changed: rewrite OpenCode's config (reloading it when idle) and tell the panes.</summary>
    private void Changed()
    {
        Interlocked.Increment(ref _revision);
        if (WriteConfig()) _ = ReloadWhenIdleAsync();
        QueueStatus();
    }

    // ───────────── Agent ─────────────

    public async Task<OpResult> AgentAsync(string action)
    {
        switch (action)
        {
            case "start": await EnsureAgentAsync(); break;
            case "stop": await Agent.StopAsync(); break;
            case "restart":
                await Agent.StopAsync();
                await EnsureAgentAsync();
                break;
            default: return OpResult.Fail("Unknown action.");
        }
        return Agent.State == AgentState.Failed ? OpResult.Fail(Agent.Error ?? "OpenCode gagal.") : OpResult.Success;
    }

    public async Task EnsureAgentAsync()
    {
        if (Agent.State is AgentState.Running or AgentState.Starting) return;
        WriteConfig();
        await Agent.StartAsync(_settings.OpencodePath, new Dictionary<string, string> { [OpencodeConfig.GatewayKeyVariable] = _settings.GatewayToken });
    }

    /// <summary>Regenerates the OpenCode config; true when it changed.</summary>
    private bool WriteConfig()
    {
        try
        {
            string json;
            lock (_gate) json = OpencodeConfig.Build(_settings.Providers, Gateway.Running ? Gateway.BaseUrl : "http://127.0.0.1:3002", _settings.DefaultModel);
            return OpencodeConfig.Write(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log("[opencode] Config tidak tertulis: " + ex.Message);
            return false;
        }
    }

    /// <summary>A reload cancels pending permission asks, so it waits until no session is working.</summary>
    private async Task ReloadWhenIdleAsync()
    {
        if (Agent.State != AgentState.Running) return;
        if (!_busy.IsEmpty)
        {
            _reloadPending = true;
            return;
        }
        _reloadPending = false;
        try
        {
            using var request = Agent.Request(HttpMethod.Post, "/api/location/reload");
            using var response = await Agent.SendAsync(request, _shutdown.Token);
            _log(response.IsSuccessStatusCode ? "[opencode] Daftar model di-reload." : $"[opencode] Reload config: HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _log("[opencode] Reload config gagal: " + ex.Message);
        }
    }

    // ───────────── General settings, projects ─────────────

    public OpResult SaveSettings(CodeSettingsRequest request)
    {
        lock (_gate)
        {
            if (request.FallbackModels is { } fallbacks)
                _settings.FallbackModels = fallbacks.Select(f => f.Trim()).Where(f => f.Length > 0).Distinct().Take(5).ToList();
            if (request.DefaultModel is { Length: > 0 } model) _settings.DefaultModel = model;
            if (request.OpencodePath != null) _settings.OpencodePath = request.OpencodePath.Trim().Trim('"');
            if (request.PermissionMode is "ask" or "auto" or "bypass") _settings.PermissionMode = request.PermissionMode;
            _settings.Save();
        }
        Changed();
        return new OpResult(true, Message: "Settings tersimpan.");
    }

    public string? FirstProject() { lock (_gate) return _settings.Projects.FirstOrDefault(); }

    public string AddProject(string folder)
    {
        lock (_gate)
        {
            _settings.TouchProject(folder);
            _settings.Save();
        }
        QueueStatus();
        return folder;
    }

    public void ForgetProject(string folder)
    {
        lock (_gate)
        {
            _settings.Projects.RemoveAll(p => string.Equals(p, folder, StringComparison.OrdinalIgnoreCase));
            _settings.Save();
        }
        QueueStatus();
    }

    public void SetSessionModel(string session, string model)
    {
        lock (_gate)
        {
            _settings.SessionModels[session] = model;
            if (_settings.SessionModels.Count > 500)
                foreach (string old in _settings.SessionModels.Keys.Take(_settings.SessionModels.Count - 500).ToList())
                    _settings.SessionModels.Remove(old);
            _settings.Save();
        }
    }

    public Dictionary<string, string> SessionModels()
    {
        lock (_gate) return new Dictionary<string, string>(_settings.SessionModels);
    }

    private const int PromptHistoryMax = 200;
    private const int PromptHistoryMaxLength = 16 * 1024;

    /// <summary>Puts a sent prompt at the front of the history (an identical older entry moves up instead of repeating).</summary>
    public List<string> AddPrompt(string text)
    {
        text = text.Trim();
        lock (_gate)
        {
            if (text.Length is > 0 and <= PromptHistoryMaxLength)
            {
                _settings.PromptHistory.RemoveAll(p => p == text);
                _settings.PromptHistory.Insert(0, text);
                if (_settings.PromptHistory.Count > PromptHistoryMax)
                    _settings.PromptHistory.RemoveRange(PromptHistoryMax, _settings.PromptHistory.Count - PromptHistoryMax);
                _settings.Save();
            }
            return [.. _settings.PromptHistory];
        }
    }

    public List<string> PromptHistory()
    {
        lock (_gate) return [.. _settings.PromptHistory];
    }

    public CodeStatusDto Status()
    {
        lock (_gate)
        {
            var usable = _settings.Providers.Where(Usable).ToList();
            string? exe = Agent.ExePath ?? OpencodeHost.FindExe(_settings.OpencodePath);
            return new CodeStatusDto(
                Agent.State.ToString().ToLowerInvariant(), Agent.Error, Agent.Version, exe,
                Gateway.Running, Gateway.Port, Gateway.Error,
                !_fetching.IsEmpty, Volatile.Read(ref _revision),
                usable.Count(p => p.Error == null && p.Models.Count > 0),
                usable.Sum(p => p.Models.Count(m => m.On)), usable.Sum(p => p.Models.Count(m => !m.On)),
                _settings.DefaultModel, [.. _settings.FallbackModels], [.. _settings.Projects], _settings.OpencodePath,
                [.. _busy.Keys], _settings.PermissionMode);
        }
    }

    // ───────────── Live events ─────────────

    public async IAsyncEnumerable<CodeLiveMessage> Subscribe([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var channel = Channel.CreateBounded<CodeLiveMessage>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });
        _subscribers[channel] = 0;
        try
        {
            yield return new CodeLiveMessage("status", Status());
            while (await channel.Reader.WaitToReadAsync(token))
                while (channel.Reader.TryRead(out var message))
                    yield return message;
        }
        finally
        {
            _subscribers.TryRemove(channel, out _);
        }
    }

    private void Broadcast(CodeLiveMessage message)
    {
        foreach (var channel in _subscribers.Keys) channel.Writer.TryWrite(message);
    }

    /// <summary>Status changes come in bursts (a fetch, a start); send one status per burst.</summary>
    private void QueueStatus()
    {
        if (Interlocked.Exchange(ref _statusQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            Interlocked.Exchange(ref _statusQueued, 0);
            Broadcast(new CodeLiveMessage("status", Status()));
        });
    }

    private void EnsureEventLoop()
    {
        if (_eventLoop is { IsCompleted: false }) return;
        _eventLoop = Task.Run(EventLoopAsync);
    }

    /// <summary>Reads OpenCode's server events (SSE) while it runs and passes session and permission events on.</summary>
    private async Task EventLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested && Agent.State == AgentState.Running)
        {
            try
            {
                using var request = Agent.Request(HttpMethod.Get, "/api/event");
                request.Headers.Accept.ParseAdd("text/event-stream");
                using var response = await Agent.SendAsync(request, _shutdown.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(_shutdown.Token);
                using var reader = new StreamReader(stream);
                var data = new System.Text.StringBuilder();
                while (await reader.ReadLineAsync(_shutdown.Token) is { } line)
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        data.Append(line.AsSpan(5).TrimStart());
                        continue;
                    }
                    if (line.Length != 0 || data.Length == 0) continue;
                    HandleEvent(data.ToString());
                    data.Clear();
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // The server restarted or the stream dropped: reconnect while it runs.
            }
            await Task.Delay(1000);
        }
    }

    private void HandleEvent(string json)
    {
        JsonElement element;
        try
        {
            using var doc = JsonDocument.Parse(json);
            element = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }
        string type = element.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        string? session = element.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
            && d.TryGetProperty("sessionID", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;

        bool busyChanged = false;
        if (session != null)
        {
            if (type == "session.execution.started") busyChanged = _busy.TryAdd(session, 0);
            else if (type.StartsWith("session.execution.", StringComparison.Ordinal)) busyChanged = _busy.TryRemove(session, out _);
        }
        if (busyChanged)
        {
            QueueStatus();
            if (_busy.IsEmpty && _reloadPending) _ = ReloadWhenIdleAsync();
        }

        if (type.StartsWith("session.", StringComparison.Ordinal) || type.StartsWith("permission.", StringComparison.Ordinal) || type == "location.shutdown")
            Broadcast(new CodeLiveMessage("oc", element));
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        await Agent.StopAsync();
        Agent.Dispose();
        await Gateway.DisposeAsync();
        _fetcher.Dispose();
        foreach (var channel in _subscribers.Keys) channel.Writer.TryComplete();
    }
}
