using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace FreeLLMAPI.Launcher;

// Server control, maintenance, settings and state for the web panels. It all runs on the UI
// thread (WebHost marshals requests here), so launcher state needs no locking. Nothing here
// shows UI: results go back to the panel that asked, progress goes to the log.
internal sealed partial class MainForm
{
    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);

    private static string AppVersion => Application.ProductVersion.Split('+')[0];

    private readonly ServerController _server = new();
    private LauncherSettings _settings = LauncherSettings.Load();
    private string? _operation;   // The running maintenance job, if any; one at a time.
    private StateDto? _published; // Last state sent to the panels; read by new streams off the UI thread.
    private bool _pinging;
    private int? _crashCode;
    private int _activePort;
    private ServerState? _state;
    private string? _nodePath;
    private string? _nodeVersion;
    private bool _logVisible;

    private bool Busy => _operation != null;
    // The service serves what it was installed with until the new settings are applied to it.
    private int CurrentPort => ServiceMode ? _serviceConfig?.Port ?? _settings.Port : _server.IsRunning ? _activePort : _settings.Port;
    private string CurrentHost => ServiceMode ? _serviceConfig?.Host ?? _settings.Host : _settings.Host;
    private bool CurrentAllowLan => CurrentHost == "0.0.0.0";
    private string DashboardUrl => $"http://localhost:{CurrentPort}/";

    private void Log(string message) => _events.Log("[launcher] " + message);

    // ───────────────────────────── Server ─────────────────────────────

    internal async Task<OpResult> StartServerAsync()
    {
        if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
        return await StartServerCoreAsync();
    }

    private async Task<OpResult> StartServerCoreAsync()
    {
        if (ServerRunning) return OpResult.Success;
        string repo = _settings.RepoPath;

        if (!Locator.IsRepo(repo))
            return OpResult.Fail("Folder FreeLLMAPI belum di-set. Buka Settings untuk memilihnya.");
        // The service runs the node.exe it was installed with.
        if (!ServiceMode && (_nodePath == null || _nodeVersion == null))
            return OpResult.Fail("Node.js not found. Install Node.js 22 LTS dari nodejs.org, atau set path node.exe di Settings.");
        if (!ServiceMode && !Locator.IsSupportedNode(_nodeVersion!))
            return OpResult.Fail($"Node v{_nodeVersion} not supported oleh FreeLLMAPI. Butuh version >=20.18 dan <25 (recommended 22 LTS).");
        if (await ServerController.PingAsync(CurrentPort))
        {
            await RefreshStateAsync();
            return OpResult.Fail($"Port {CurrentPort} sudah dipakai server FreeLLMAPI lain.");
        }
        if (!Locator.HasDependencies(repo) || !Locator.IsBuilt(repo))
            return new OpResult(false, "FreeLLMAPI belum di-install atau di-build.", NeedsBuild: true);

        if (EnvFile.CreateForFreshInstall(repo, CurrentPort))
            Log("Membuat .env baru dengan ENCRYPTION_KEY random. Backup file ini bersama server\\data.");

        if (ServiceMode) return await StartServiceAsync();

        bool production = EnvFile.HasEncryptionKey(repo)
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENCRYPTION_KEY"));
        if (!production)
            Log("Warning: ENCRYPTION_KEY tidak ada di .env. Server pakai dev key otomatis (server\\data\\.encryption-key).");

        _crashCode = null;
        _activePort = _settings.Port;
        Log($"Starting server di {_settings.Host}:{_activePort} …");
        try
        {
            _server.Start(repo, _nodePath!, _activePort, _settings.Host, production);
        }
        catch (Exception ex)
        {
            _crashCode = -1;
            await RefreshStateAsync();
            return OpResult.Fail("Failed to start node: " + ex.Message);
        }
        await RefreshStateAsync();
        return OpResult.Success;
    }

    internal async Task<OpResult> StopServerAsync()
    {
        if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
        return await StopServerCoreAsync();
    }

    private async Task<OpResult> StopServerCoreAsync()
    {
        if (!ServerRunning) return OpResult.Success;
        if (ServiceMode) return await StopServiceAsync();
        Log("Stopping server …");
        await _server.StopAsync();
        _crashCode = null;
        Log("Server stopped.");
        await RefreshStateAsync();
        return OpResult.Success;
    }

    internal async Task<OpResult> RestartServerAsync()
    {
        if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
        var stop = await StopServerCoreAsync();
        return stop.Ok ? await StartServerCoreAsync() : stop;
    }

    internal Task<OpResult> ToggleServerAsync() => ServerRunning ? StopServerAsync() : StartServerAsync();

    private void OnServerCrashed(int code)
    {
        _crashCode = code;
        Log($"Server crash (exit code {code}). Cek log di atas untuk penyebabnya.");
        ShowLog(true);
        if (!Visible)
            _tray.ShowBalloonTip(5000, "Server FreeLLMAPI crash", $"Exit code {code}. Buka launcher untuk cek log.", ToolTipIcon.Error);
        _ = RefreshStateAsync();
    }

    // ───────────────────────────── Maintenance ─────────────────────────────

    /// <summary>
    /// Starts a long job and returns at once: progress goes to the log, and its end to an
    /// "operation" event the panels turn into a message.
    /// </summary>
    private OpResult StartOperation(string name, Func<Task<OpResult>> work)
    {
        if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
        if (!Locator.IsRepo(_settings.RepoPath)) return OpResult.Fail("Folder FreeLLMAPI belum di-set.");

        _operation = name;
        _events.Publish("operation", new OperationDto(name, "started", null));
        ShowLog(true);
        _ = RefreshStateAsync();
        BeginInvoke(async () =>
        {
            OpResult result;
            try { result = await work(); }
            catch (Exception ex) { result = OpResult.Fail(ex.Message); }
            _operation = null;
            if (!result.Ok) Log("Failed: " + result.Error);
            _events.Publish("operation", new OperationDto(name, result.Ok ? "succeeded" : "failed", result.Ok ? result.Message : result.Error));
            await RefreshStateAsync();
        });
        return OpResult.Success;
    }

    internal OpResult StartInstallBuild(bool startAfter) => StartOperation("Install & build", async () =>
    {
        bool wasRunning = ServerRunning;
        var result = await RunCommandsAsync("npm ci", "npm run build");
        if (!result.Ok) return result;
        if (wasRunning || startAfter)
        {
            var start = await StartServerCoreAsync();
            if (!start.Ok) return start;
        }
        return new OpResult(true, Message: "Dependencies ter-install dan FreeLLMAPI selesai di-build.");
    });

    internal async Task<UpdateCheckDto> CheckUpdateAsync()
    {
        string repo = _settings.RepoPath;
        if (Busy) return new UpdateCheckDto(false, $"Tunggu {_operation} selesai.", 0, []);
        if (!Locator.IsRepo(repo)) return new UpdateCheckDto(false, "Folder FreeLLMAPI belum di-set.", 0, []);
        if (!Directory.Exists(Path.Combine(repo, ".git")))
            return new UpdateCheckDto(false, "Folder ini bukan git clone, jadi auto-update tidak tersedia.", 0, []);

        _operation = "Check update";
        await RefreshStateAsync();
        try
        {
            Log("$ git fetch");
            if (await _server.RunCommandAsync(repo, _nodePath, "git fetch --quiet") != 0)
                return new UpdateCheckDto(false, "git fetch failed. Cek internet connection dan log.", 0, []);
            var count = new List<string>();
            await _server.RunCommandAsync(repo, _nodePath, "git rev-list --count HEAD..@{u}", count);
            int behind = int.TryParse(count.LastOrDefault()?.Trim(), out int n) ? n : 0;
            var commits = new List<string>();
            if (behind > 0)
                await _server.RunCommandAsync(repo, _nodePath, "git log --oneline --no-decorate -n 12 HEAD..@{u}", commits);
            Log(behind == 0 ? "Sudah up to date." : $"Ada {behind} commit baru.");
            return new UpdateCheckDto(true, null, behind, [.. commits]);
        }
        finally
        {
            _operation = null;
            await RefreshStateAsync();
        }
    }

    internal OpResult StartUpdate() => StartOperation("Update", async () =>
    {
        string repo = _settings.RepoPath;
        bool wasRunning = ServerRunning;
        string lockBefore = FileHash(Path.Combine(repo, "package-lock.json"));
        var pull = await RunCommandsAsync("git pull --ff-only");
        if (!pull.Ok) return pull;

        // Reinstall only when the lockfile moved; always rebuild.
        bool lockChanged = FileHash(Path.Combine(repo, "package-lock.json")) != lockBefore;
        if (!lockChanged) Log("Dependencies tidak berubah, skip npm ci.");
        var build = lockChanged ? await RunCommandsAsync("npm ci", "npm run build") : await RunCommandsAsync("npm run build");
        if (!build.Ok) return build;
        if (wasRunning)
        {
            var start = await StartServerCoreAsync();
            if (!start.Ok) return start;
        }
        return new OpResult(true, Message: "FreeLLMAPI sudah di-update ke version terbaru.");
    });

    /// <summary>Stops the server, then runs the commands in order; stops at the first failure.</summary>
    private async Task<OpResult> RunCommandsAsync(params string[] commands)
    {
        var stop = await StopServerCoreAsync();
        if (!stop.Ok) return stop;
        foreach (var command in commands)
        {
            Log("$ " + command);
            int code = await _server.RunCommandAsync(_settings.RepoPath, _nodePath, command);
            if (code != 0) return OpResult.Fail($"\"{command}\" failed (exit code {code}). Cek log untuk detail.");
        }
        return OpResult.Success;
    }

    private static string FileHash(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // ───────────────────────────── Settings & shell actions ─────────────────────────────

    internal SettingsDto GetSettings() => new(
        _settings.RepoPath, _settings.NodePath, _settings.Port, _settings.AllowLan, _settings.AutoStartServer, RunAtLogin.IsEnabled());

    internal async Task<OpResult> SaveSettingsAsync(SettingsDto dto)
    {
        string repo = dto.RepoPath.Trim();
        string node = dto.NodePath.Trim();
        if (!Locator.IsRepo(repo))
            return OpResult.Fail("Folder itu bukan folder FreeLLMAPI (tidak ada package.json dan server\\package.json).");
        if (node.Length > 0 && !File.Exists(node))
            return OpResult.Fail("File node.exe not found.");
        if (dto.Port is < 1 or > 65535)
            return OpResult.Fail("Port harus antara 1 dan 65535.");

        var old = _settings;
        _settings = new LauncherSettings
        {
            RepoPath = repo,
            NodePath = node,
            Port = dto.Port,
            AllowLan = dto.AllowLan,
            AutoStartServer = dto.AutoStartServer,
        };
        _settings.Save();
        try
        {
            RunAtLogin.Set(dto.RunAtLogin);
        }
        catch (Exception ex)
        {
            Log("Failed to set autostart: " + ex.Message);
        }
        ResolveNode();
        Log("Settings saved.");
        await RefreshStateAsync();

        bool serverAffected = old.Port != _settings.Port || old.AllowLan != _settings.AllowLan
            || !string.Equals(old.RepoPath, _settings.RepoPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(old.NodePath, _settings.NodePath, StringComparison.OrdinalIgnoreCase);
        // The service keeps what it was installed with until the settings are applied to it.
        return ServiceMode
            ? new OpResult(true, ServiceApply: ServiceOutdated() != null)
            : new OpResult(true, RestartSuggested: serverAffected && _server.IsRunning);
    }

    internal KeyResult UnifiedKey()
    {
        string repo = _settings.RepoPath;
        if (!Locator.IsRepo(repo)) return new KeyResult(null, "Folder FreeLLMAPI belum di-set.");
        try
        {
            return FreeLlmDatabase.ReadUnifiedKey(repo) is { Length: > 0 } key
                ? new KeyResult(key, null)
                : new KeyResult(null, "Database belum ada. Start server sekali dulu.");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            return new KeyResult(null, "Failed to read database: " + ex.Message);
        }
    }

    internal static NodeInfoDto NodeInfo(string configured)
    {
        var node = Locator.FindNode(configured.Trim());
        var version = node == null ? null : Locator.NodeVersion(node);
        return new NodeInfoDto(version != null, node, version, version != null && Locator.IsSupportedNode(version));
    }

    internal OpResult CreateShortcut()
    {
        try
        {
            Shell.CreateDesktopShortcut();
            return new OpResult(true, Message: "Shortcut \"FreeLLMAPI Launcher\" dibuat di Desktop.");
        }
        catch (Exception ex)
        {
            return OpResult.Fail("Failed to create shortcut: " + ex.Message);
        }
    }

    internal OpResult Open(string target)
    {
        string repo = _settings.RepoPath;
        switch (target)
        {
            case "browser":
                OpenInBrowser();
                return OpResult.Success;
            case "folder" when Locator.IsRepo(repo):
                Shell.Open(repo);
                return OpResult.Success;
            case "env" when Locator.IsRepo(repo):
                string env = EnvFile.PathIn(repo);
                if (!File.Exists(env)) return OpResult.Fail(".env belum ada. File ini dibuat otomatis saat server pertama kali start.");
                System.Diagnostics.Process.Start("notepad.exe", $"\"{env}\"");
                return OpResult.Success;
            case "folder" or "env":
                return OpResult.Fail("Folder FreeLLMAPI belum di-set.");
            case "service-logs":
                if (!Directory.Exists(ServiceLayout.LogsDir)) return OpResult.Fail("Service log folder belum ada.");
                Shell.Open(ServiceLayout.LogsDir);
                return OpResult.Success;
            default:
                return OpResult.Fail("Unknown target.");
        }
    }

    private void OpenInBrowser() => Shell.Open(DashboardUrl);

    private void ResolveNode()
    {
        _nodePath = Locator.FindNode(_settings.NodePath);
        _nodeVersion = _nodePath == null ? null : Locator.NodeVersion(_nodePath);
        if (_nodePath == null || _nodeVersion == null)
            Log("Node.js not found.");
        else
            Log($"Node.js v{_nodeVersion} ({_nodePath})"
                + (Locator.IsSupportedNode(_nodeVersion) ? "" : " — NOT SUPPORTED, butuh >=20.18 dan <25"));
    }

    // ───────────────────────────── State ─────────────────────────────

    private async Task RefreshStateAsync()
    {
        if (_pinging) return;
        _pinging = true;
        try
        {
            RefreshService();
            bool alive = await ServerController.PingAsync(CurrentPort);
            ApplyState(
                Busy ? ServerState.Busy
                : ServiceMode ? ServiceState(alive)
                : _server.IsRunning ? (alive ? ServerState.Running : ServerState.Starting)
                : alive ? ServerState.External
                : _crashCode != null ? ServerState.Crashed
                : ServerState.Stopped);
        }
        finally
        {
            _pinging = false;
        }
    }

    private void ApplyState(ServerState state)
    {
        bool changed = _state != state;
        _state = state;
        var (title, detail) = Describe(state);
        ShowStatus(state, title, detail);
        if (changed) UpdateDashboard();
        // A crash of the launcher's own node is reported by OnServerCrashed.
        if (changed && state == ServerState.Crashed && ServiceMode) OnServiceCrashed();
        PublishState();
    }

    private (string Title, string Detail) Describe(ServerState state) => state switch
    {
        ServerState.Running => ("Running", DashboardUrl),
        ServerState.Starting => ("Starting …", "Menunggu server ready"),
        ServerState.External => ("Running (external)", "Server ini di-run dari luar launcher, jadi launcher tidak bisa stop."),
        ServerState.Crashed when ServiceMode => ("Crashed", $"Exit code {_crashCode}. Windows akan auto-restart; cek log."),
        ServerState.Crashed => ("Crashed", $"Exit code {_crashCode}. Cek log."),
        ServerState.Busy => (_operation + " …", "Progress ada di log."),
        _ => ("Stopped", Locator.IsRepo(_settings.RepoPath) ? "Klik Start server." : "Set folder FreeLLMAPI di Settings."),
    };

    internal StateDto BuildState()
    {
        var state = _state ?? ServerState.Stopped;
        var (title, detail) = Describe(state);
        bool ours = ServerRunning;
        bool repoOk = Locator.IsRepo(_settings.RepoPath);
        return new StateDto(
            Version: AppVersion,
            State: state.ToString().ToLowerInvariant(),
            Title: title,
            Detail: detail,
            Running: ours,
            CanToggle: state is not (ServerState.Busy or ServerState.External),
            CanRestart: ours && state != ServerState.Busy,
            CanMaintain: repoOk && state is not (ServerState.Busy or ServerState.External),
            CanReload: state is ServerState.Running or ServerState.External,
            Port: CurrentPort,
            Host: CurrentHost,
            AllowLan: CurrentAllowLan,
            ApiUrl: $"http://localhost:{CurrentPort}/v1",
            AnthropicUrl: $"http://localhost:{CurrentPort}",
            DashboardUrl: DashboardUrl,
            LanUrl: CurrentAllowLan && Shell.LanAddress() is { } ip ? $"http://{ip}:{CurrentPort}" : null,
            NodeVersion: _nodeVersion,
            NodePath: _nodePath,
            NodeSupported: _nodeVersion != null && Locator.IsSupportedNode(_nodeVersion),
            RepoPath: _settings.RepoPath,
            RepoOk: repoOk,
            LogVisible: _logVisible,
            BusyTitle: _operation,
            CrashCode: _crashCode,
            ServiceInstalled: ServiceMode,
            ServiceAvailable: _bundledServiceHash != null,
            ServiceOutdated: ServiceOutdated());
    }

    /// <summary>Sends the state to the panels when anything in it changed.</summary>
    private void PublishState()
    {
        var state = BuildState();
        if (state == _published) return; // Records compare by value.
        Volatile.Write(ref _published, state);
        _events.Publish("state", state);
    }
}
