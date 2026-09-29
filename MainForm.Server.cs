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
    private int CurrentPort => _server.IsRunning ? _activePort : _settings.Port;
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
        if (_server.IsRunning) return OpResult.Success;
        string repo = _settings.RepoPath;

        if (!Locator.IsRepo(repo))
            return OpResult.Fail("Folder FreeLLMAPI belum diatur. Buka Pengaturan untuk memilihnya.");
        if (_nodePath == null || _nodeVersion == null)
            return OpResult.Fail("Node.js tidak ditemukan. Install Node.js 22 LTS dari nodejs.org, atau atur lokasi node.exe di Pengaturan.");
        if (!Locator.IsSupportedNode(_nodeVersion))
            return OpResult.Fail($"Node v{_nodeVersion} tidak didukung FreeLLMAPI. Butuh versi >=20.18 dan <25 (disarankan 22 LTS).");
        if (await ServerController.PingAsync(_settings.Port))
        {
            await RefreshStateAsync();
            return OpResult.Fail($"Port {_settings.Port} sudah dipakai server FreeLLMAPI lain.");
        }
        if (!Locator.HasDependencies(repo) || !Locator.IsBuilt(repo))
            return new OpResult(false, "FreeLLMAPI belum di-install atau di-build.", NeedsBuild: true);

        if (EnvFile.CreateForFreshInstall(repo, _settings.Port))
            Log("Membuat .env baru dengan ENCRYPTION_KEY acak. Simpan file ini bersama server\\data.");

        bool production = EnvFile.HasEncryptionKey(repo)
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENCRYPTION_KEY"));
        if (!production)
            Log("Peringatan: ENCRYPTION_KEY tidak ada di .env. Server memakai kunci dev otomatis (server\\data\\.encryption-key).");

        _crashCode = null;
        _activePort = _settings.Port;
        Log($"Menjalankan server di {_settings.Host}:{_activePort} …");
        try
        {
            _server.Start(repo, _nodePath, _activePort, _settings.Host, production);
        }
        catch (Exception ex)
        {
            _crashCode = -1;
            await RefreshStateAsync();
            return OpResult.Fail("Gagal menjalankan node: " + ex.Message);
        }
        await RefreshStateAsync();
        return OpResult.Success;
    }

    internal async Task<OpResult> StopServerAsync()
    {
        if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
        await StopServerCoreAsync();
        return OpResult.Success;
    }

    private async Task StopServerCoreAsync()
    {
        if (!_server.IsRunning) return;
        Log("Menghentikan server …");
        await _server.StopAsync();
        _crashCode = null;
        Log("Server dihentikan.");
        await RefreshStateAsync();
    }

    internal async Task<OpResult> RestartServerAsync()
    {
        if (Busy) return OpResult.Fail($"Tunggu {_operation} selesai.");
        await StopServerCoreAsync();
        return await StartServerCoreAsync();
    }

    internal Task<OpResult> ToggleServerAsync() => _server.IsRunning ? StopServerAsync() : StartServerAsync();

    private void OnServerCrashed(int code)
    {
        _crashCode = code;
        Log($"Server berhenti sendiri (kode keluar {code}). Lihat log di atas untuk penyebabnya.");
        ShowLog(true);
        if (!Visible)
            _tray.ShowBalloonTip(5000, "Server FreeLLMAPI berhenti", $"Kode keluar {code}. Buka launcher untuk melihat log.", ToolTipIcon.Error);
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
        if (!Locator.IsRepo(_settings.RepoPath)) return OpResult.Fail("Folder FreeLLMAPI belum diatur.");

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
            if (!result.Ok) Log("Gagal: " + result.Error);
            _events.Publish("operation", new OperationDto(name, result.Ok ? "succeeded" : "failed", result.Ok ? result.Message : result.Error));
            await RefreshStateAsync();
        });
        return OpResult.Success;
    }

    internal OpResult StartInstallBuild(bool startAfter) => StartOperation("Install & build", async () =>
    {
        bool wasRunning = _server.IsRunning;
        var result = await RunCommandsAsync("npm ci", "npm run build");
        if (!result.Ok) return result;
        if (wasRunning || startAfter)
        {
            var start = await StartServerCoreAsync();
            if (!start.Ok) return start;
        }
        return new OpResult(true, Message: "Dependensi ter-install dan FreeLLMAPI selesai di-build.");
    });

    internal async Task<UpdateCheckDto> CheckUpdateAsync()
    {
        string repo = _settings.RepoPath;
        if (Busy) return new UpdateCheckDto(false, $"Tunggu {_operation} selesai.", 0, []);
        if (!Locator.IsRepo(repo)) return new UpdateCheckDto(false, "Folder FreeLLMAPI belum diatur.", 0, []);
        if (!Directory.Exists(Path.Combine(repo, ".git")))
            return new UpdateCheckDto(false, "Folder ini bukan hasil git clone, jadi update otomatis tidak tersedia.", 0, []);

        _operation = "Mengecek update";
        await RefreshStateAsync();
        try
        {
            Log("$ git fetch");
            if (await _server.RunCommandAsync(repo, _nodePath, "git fetch --quiet") != 0)
                return new UpdateCheckDto(false, "git fetch gagal. Cek koneksi internet dan lihat log.", 0, []);
            var count = new List<string>();
            await _server.RunCommandAsync(repo, _nodePath, "git rev-list --count HEAD..@{u}", count);
            int behind = int.TryParse(count.LastOrDefault()?.Trim(), out int n) ? n : 0;
            var commits = new List<string>();
            if (behind > 0)
                await _server.RunCommandAsync(repo, _nodePath, "git log --oneline --no-decorate -n 12 HEAD..@{u}", commits);
            Log(behind == 0 ? "Sudah versi terbaru." : $"Ada {behind} perubahan baru.");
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
        bool wasRunning = _server.IsRunning;
        string lockBefore = FileHash(Path.Combine(repo, "package-lock.json"));
        var pull = await RunCommandsAsync("git pull --ff-only");
        if (!pull.Ok) return pull;

        // Reinstall only when the lockfile moved; always rebuild.
        bool lockChanged = FileHash(Path.Combine(repo, "package-lock.json")) != lockBefore;
        if (!lockChanged) Log("Dependensi tidak berubah, lewati npm ci.");
        var build = lockChanged ? await RunCommandsAsync("npm ci", "npm run build") : await RunCommandsAsync("npm run build");
        if (!build.Ok) return build;
        if (wasRunning)
        {
            var start = await StartServerCoreAsync();
            if (!start.Ok) return start;
        }
        return new OpResult(true, Message: "FreeLLMAPI sudah diperbarui ke versi terbaru.");
    });

    /// <summary>Stops the server, then runs the commands in order; stops at the first failure.</summary>
    private async Task<OpResult> RunCommandsAsync(params string[] commands)
    {
        if (_server.IsRunning)
        {
            Log("Menghentikan server sementara …");
            await _server.StopAsync();
            await RefreshStateAsync();
        }
        foreach (var command in commands)
        {
            Log("$ " + command);
            int code = await _server.RunCommandAsync(_settings.RepoPath, _nodePath, command);
            if (code != 0) return OpResult.Fail($"\"{command}\" gagal (kode keluar {code}). Lihat log untuk detailnya.");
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
            return OpResult.Fail("File node.exe tidak ditemukan.");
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
            Log("Gagal mengatur autostart: " + ex.Message);
        }
        ResolveNode();
        Log("Pengaturan disimpan.");
        await RefreshStateAsync();

        bool serverAffected = old.Port != _settings.Port || old.AllowLan != _settings.AllowLan
            || !string.Equals(old.RepoPath, _settings.RepoPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(old.NodePath, _settings.NodePath, StringComparison.OrdinalIgnoreCase);
        return new OpResult(true, RestartSuggested: serverAffected && _server.IsRunning);
    }

    internal KeyResult UnifiedKey()
    {
        string repo = _settings.RepoPath;
        if (!Locator.IsRepo(repo)) return new KeyResult(null, "Folder FreeLLMAPI belum diatur.");
        try
        {
            return FreeLlmDatabase.ReadUnifiedKey(repo) is { Length: > 0 } key
                ? new KeyResult(key, null)
                : new KeyResult(null, "Database belum ada. Jalankan server sekali dulu.");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            return new KeyResult(null, "Gagal membaca database: " + ex.Message);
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
            return OpResult.Fail("Gagal membuat shortcut: " + ex.Message);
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
                if (!File.Exists(env)) return OpResult.Fail(".env belum ada. File ini dibuat otomatis saat server pertama kali dijalankan.");
                System.Diagnostics.Process.Start("notepad.exe", $"\"{env}\"");
                return OpResult.Success;
            case "folder" or "env":
                return OpResult.Fail("Folder FreeLLMAPI belum diatur.");
            default:
                return OpResult.Fail("Target tidak dikenal.");
        }
    }

    private void OpenInBrowser() => Shell.Open(DashboardUrl);

    private void ResolveNode()
    {
        _nodePath = Locator.FindNode(_settings.NodePath);
        _nodeVersion = _nodePath == null ? null : Locator.NodeVersion(_nodePath);
        if (_nodePath == null || _nodeVersion == null)
            Log("Node.js tidak ditemukan.");
        else
            Log($"Node.js v{_nodeVersion} ({_nodePath})"
                + (Locator.IsSupportedNode(_nodeVersion) ? "" : " — TIDAK DIDUKUNG, butuh >=20.18 dan <25"));
    }

    // ───────────────────────────── State ─────────────────────────────

    private async Task RefreshStateAsync()
    {
        if (_pinging) return;
        _pinging = true;
        try
        {
            bool alive = await ServerController.PingAsync(CurrentPort);
            ApplyState(
                Busy ? ServerState.Busy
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
        PublishState();
    }

    private (string Title, string Detail) Describe(ServerState state) => state switch
    {
        ServerState.Running => ("Berjalan", DashboardUrl),
        ServerState.Starting => ("Memulai …", "Menunggu server siap"),
        ServerState.External => ("Berjalan di luar launcher", "Server ini dijalankan dari tempat lain, jadi launcher tidak bisa menghentikannya."),
        ServerState.Crashed => ("Berhenti karena error", $"Kode keluar {_crashCode}. Lihat log."),
        ServerState.Busy => (_operation + " …", "Lihat progres di log."),
        _ => ("Berhenti", Locator.IsRepo(_settings.RepoPath) ? "Klik Jalankan untuk memulai." : "Atur folder FreeLLMAPI di Pengaturan."),
    };

    internal StateDto BuildState()
    {
        var state = _state ?? ServerState.Stopped;
        var (title, detail) = Describe(state);
        bool ours = _server.IsRunning;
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
            Host: _settings.Host,
            AllowLan: _settings.AllowLan,
            ApiUrl: $"http://localhost:{CurrentPort}/v1",
            AnthropicUrl: $"http://localhost:{CurrentPort}",
            DashboardUrl: DashboardUrl,
            LanUrl: _settings.AllowLan && Shell.LanAddress() is { } ip ? $"http://{ip}:{CurrentPort}" : null,
            NodeVersion: _nodeVersion,
            NodePath: _nodePath,
            NodeSupported: _nodeVersion != null && Locator.IsSupportedNode(_nodeVersion),
            RepoPath: _settings.RepoPath,
            RepoOk: repoOk,
            LogVisible: _logVisible,
            BusyTitle: _operation,
            CrashCode: _crashCode);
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
