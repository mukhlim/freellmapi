using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using FreeLLMAPI.Launcher.Code;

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
    private OperationDto? _lastOperation; // Replayed after a live connection reconnects.
    private StateDto? _published; // Last state sent to the panels; read by new streams off the UI thread.
    private bool _pinging;
    private int? _crashCode;
    private int _activePort;
    private ServerState? _state;
    private string? _nodePath;
    private string? _nodeVersion;
    private string? _upstreamVersion; // The FreeLLMAPI release the checkout is at, e.g. "v0.16.27+1".
    private int? _apiMs;              // Round trip to /v1 at the last health check; null when it did not answer.
    private bool? _internet;          // Windows' internet status at the last health check.
    private bool _logVisible;

    private bool Busy => _operation != null;
    // The service serves what it was installed with until the new settings are applied to it.
    private int CurrentPort => ServiceMode ? _serviceConfig?.Port ?? _settings.Port : _server.IsRunning ? _activePort : _settings.Port;
    private string CurrentHost => ServiceMode ? _serviceConfig?.Host ?? _settings.Host : _settings.Host;
    private bool CurrentAllowLan => CurrentHost == "0.0.0.0";
    // The dashboard is served by the launcher's own WebHost (random port), not the server (CurrentPort).
    // Use 127.0.0.1 so it matches the cookie domain set by WebHost.Harden.
    private string DashboardUrl => $"http://127.0.0.1:{_host.Port}/";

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
            return OpResult.Fail($"Node v{_nodeVersion} not supported oleh FreeLLMAPI. Butuh version >=20.18 dan <27 (recommended 22 LTS).");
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
        PublishOperation(new OperationDto(name, "started", null));
        _logNavigator.SelectedPage = _processPage;
        ShowLog(true);
        _ = RefreshStateAsync();
        BeginInvoke(async () =>
        {
            OpResult result;
            try
            {
                await WaitForBackgroundFetchAsync();
                result = await work();
            }
            catch (Exception ex) { result = OpResult.Fail(ex.Message); }
            _operation = null;
            ResolveUpstream();
            await ReadUpdateStatusAsync(announce: false);
            if (!result.Ok) Log("Failed: " + result.Error);
            PublishOperation(new OperationDto(name, result.Ok ? "succeeded" : "failed", result.Ok ? result.Message : result.Error));
            await RefreshStateAsync();
        });
        return OpResult.Success;
    }

    private void PublishOperation(OperationDto operation)
    {
        Volatile.Write(ref _lastOperation, operation);
        _events.Publish("operation", operation);
    }

    internal OpResult StartInstallBuild(bool startAfter) => StartOperation("Install & build", async () =>
    {
        bool wasRunning = ServerRunning;
        var result = await InstallAndBuildAsync(install: true);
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
            await WaitForBackgroundFetchAsync();
            Log("$ git fetch");
            if (await _server.RunCommandAsync(repo, _nodePath, "git fetch --quiet") != 0)
                return new UpdateCheckDto(false, "git fetch failed. Cek internet connection dan log.", 0, []);
            var count = new List<string>();
            await _server.RunCommandAsync(repo, _nodePath, "git rev-list --count HEAD..@{u}", count);
            int behind = int.TryParse(count.LastOrDefault()?.Trim(), out int n) ? n : 0;
            var commits = new List<string>();
            if (behind > 0)
                await _server.RunCommandAsync(repo, _nodePath, "git log --oneline --no-decorate -n 12 HEAD..@{u}", commits);
            ResolveUpstream();
            string? latest = behind > 0 ? Locator.UpstreamVersion(repo, "@{u}") : _upstreamVersion;
            _updateCheckedAt = DateTimeOffset.Now;
            _nextUpdateCheck = DateTimeOffset.Now + UpdateCheckEvery;
            ApplyUpdateStatus(behind, latest, announce: false); // The dialog shows it already.
            Log(behind == 0
                ? $"Sudah up to date ({_upstreamVersion ?? "no version tag"})."
                : $"Ada {behind} commit baru: {_upstreamVersion ?? "?"} → {latest ?? "?"}.");
            return new UpdateCheckDto(true, null, behind, [.. commits], _upstreamVersion, latest);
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

        // Always rebuild. npm ci wipes node_modules first, so it only runs when the lockfile
        // moved; Bun's install is incremental (~0.2 s when nothing changed), so it always runs.
        bool lockChanged = FileHash(Path.Combine(repo, "package-lock.json")) != lockBefore;
        bool install = lockChanged || Locator.FindBun() != null;
        if (!install) Log("Dependencies tidak berubah, skip npm ci.");
        var build = await InstallAndBuildAsync(install);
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
            var result = await RunAsync(command);
            if (!result.Ok) return result;
        }
        return OpResult.Success;
    }

    /// <summary>Runs one command in the repo; <paramref name="shown"/> is what the log calls it.</summary>
    private async Task<OpResult> RunAsync(string command, string? shown = null, List<string>? capture = null)
    {
        shown ??= command;
        Log("$ " + shown);
        int code = await _server.RunCommandAsync(_settings.RepoPath, _nodePath, command, capture);
        return code == 0 ? OpResult.Success : OpResult.Fail($"\"{shown}\" failed (exit code {code}). Cek log untuk detail.");
    }

    // ───────────────────────────── Dependencies & build ─────────────────────────────
    // Bun when it is installed: its install is incremental (~0.2 s, ~20 s from scratch) where
    // `npm ci` wipes node_modules and takes over a minute. Upstream stays an npm project, so its
    // package-lock.json decides the versions either way.

    private static readonly Regex UntrustedPackage = new(@"^\.?[\\/]node_modules[\\/](\S+) @", RegexOptions.Compiled);
    private static readonly Regex WorkspaceBuild = new(@"^npm run build -w ([\w.-]+)$", RegexOptions.Compiled);
    private const string NpmTreeMarker = ".package-lock.json"; // npm's record of the node_modules it laid out.

    /// <summary>Stops the server, installs the dependencies when asked, then builds FreeLLMAPI.</summary>
    private async Task<OpResult> InstallAndBuildAsync(bool install)
    {
        var stop = await StopServerCoreAsync();
        if (!stop.Ok) return stop;
        string? bun = Locator.FindBun();
        if (bun == null) Log("Bun not found, pakai npm. Install Bun (bun.sh) supaya install & build jauh lebih cepat.");
        if (install)
        {
            var installed = bun == null ? await RunAsync("npm ci") : await BunInstallAsync(bun);
            if (!installed.Ok) return installed;
        }
        return await BuildAsync(bun);
    }

    /// <summary>
    /// As close to `npm ci` as Bun gets: it migrates package-lock.json into a bun.lock that is
    /// thrown away again (a stale one would win over the next upstream lockfile, and git must
    /// not see it), --frozen-lockfile refuses a package.json that disagrees with the lockfile,
    /// and the hoisted layout is npm's. Bun skips the install scripts of packages it doesn't
    /// trust; npm runs those afterwards, under the same node.exe as the server, so native
    /// addons are built for its ABI.
    /// </summary>
    private async Task<OpResult> BunInstallAsync(string bun)
    {
        string repo = _settings.RepoPath;
        // Bun doesn't prune what npm hoisted differently, so a tree npm laid out starts over once.
        if (File.Exists(Path.Combine(repo, "node_modules", NpmTreeMarker)))
        {
            Log("node_modules dibuat oleh npm, dikosongkan dulu supaya Bun install dari nol (sekali ini saja).");
            try { await Task.Run(() => EmptyNodeModules(repo)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return OpResult.Fail("Failed to delete node_modules: " + ex.Message);
            }
        }

        DeleteBunLock(repo);
        try
        {
            var installed = await RunAsync($"\"{bun}\" install --frozen-lockfile --linker hoisted", "bun install --frozen-lockfile --linker hoisted");
            if (!installed.Ok) return installed;

            var report = new List<string>();
            var checkedScripts = await RunAsync($"\"{bun}\" pm untrusted", "bun pm untrusted", report);
            if (!checkedScripts.Ok) return checkedScripts;
            var blocked = report.Select(line => UntrustedPackage.Match(line))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value.Replace('\\', '/'))
                .Distinct()
                .ToList();
            if (blocked.Count == 0) return OpResult.Success;
            Log($"Bun nge-block install script dari {string.Join(", ", blocked)}; di-run lewat npm.");
            return await RunAsync("npm rebuild " + string.Join(' ', blocked));
        }
        finally
        {
            DeleteBunLock(repo);
        }
    }

    /// <summary>
    /// Upstream's build script runs the workspace builds one after another; while it is only
    /// that, Bun runs them side by side (~11 s instead of ~20 s). Anything else runs as upstream
    /// wrote it, through npm. Never `bun run build`: Bun rewrites the `npm run` calls inside a
    /// script into `bun run`, which reads -w differently and runs the root build again, forever.
    /// </summary>
    private async Task<OpResult> BuildAsync(string? bun)
    {
        var workspaces = bun == null ? null : SequentialWorkspaceBuilds(_settings.RepoPath);
        if (workspaces == null) return await RunAsync("npm run build");
        string filters = string.Join(' ', workspaces.Select(w => "--filter ./" + w));
        return await RunAsync($"\"{bun}\" run {filters} build", $"bun run {filters} build");
    }

    /// <summary>The workspace folders when the root build script is exactly "npm run build -w a &amp;&amp; …", else null.</summary>
    private static List<string>? SequentialWorkspaceBuilds(string repo)
    {
        string? script;
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "package.json")));
            script = manifest.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.TryGetProperty("build", out var build) && build.ValueKind == JsonValueKind.String
                ? build.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(script)) return null;

        var workspaces = new List<string>();
        foreach (var step in script.Split("&&", StringSplitOptions.TrimEntries))
        {
            var match = WorkspaceBuild.Match(step);
            if (!match.Success || !File.Exists(Path.Combine(repo, match.Groups[1].Value, "package.json"))) return null;
            workspaces.Add(match.Groups[1].Value);
        }
        return workspaces;
    }

    /// <summary>
    /// Empties node_modules in every workspace folder, then in the repo root. npm's marker file
    /// goes last, so a wipe that fails half-way runs again next time.
    /// </summary>
    private static void EmptyNodeModules(string repo)
    {
        var dirs = new List<string>();
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "package.json")));
            if (manifest.RootElement.TryGetProperty("workspaces", out var workspaces) && workspaces.ValueKind == JsonValueKind.Array)
            {
                dirs.AddRange(workspaces.EnumerateArray()
                    .Select(w => w.GetString())
                    .Where(w => !string.IsNullOrEmpty(w) && !w.Contains('*'))
                    .Select(w => Path.Combine(repo, w!, "node_modules")));
            }
        }
        catch (JsonException) { /* The root's node_modules is the one that matters. */ }
        dirs.Add(Path.Combine(repo, "node_modules"));

        foreach (var dir in dirs.Where(Directory.Exists))
            DeleteContents(new DirectoryInfo(dir));
    }

    /// <summary>
    /// Deletes everything inside <paramref name="dir"/>. Links (npm's workspace junctions point
    /// back into the repo) are unlinked, never followed. Not Directory.Delete(recursive): it
    /// treats every junction as a volume mount point and fails with "The parameter is incorrect".
    /// </summary>
    private static void DeleteContents(DirectoryInfo dir)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos().OrderBy(e => e.Name == NpmTreeMarker))
        {
            if (entry is DirectoryInfo sub && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                DeleteContents(sub);
            else if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                entry.Attributes &= ~FileAttributes.ReadOnly;
            entry.Delete();
        }
    }

    /// <summary>Removes the bun.lock Bun migrates from package-lock.json, unless upstream ships no package-lock.json.</summary>
    private static void DeleteBunLock(string repo)
    {
        string bunLock = Path.Combine(repo, "bun.lock");
        if (File.Exists(bunLock) && File.Exists(Path.Combine(repo, "package-lock.json")))
            File.Delete(bunLock);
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
        ResolveUpstream();
        await ReadUpdateStatusAsync(announce: false);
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
            case "release":
                OpenCurrentRelease();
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
                + (Locator.IsSupportedNode(_nodeVersion) ? "" : " — NOT SUPPORTED, butuh >=20.18 dan <27"));
    }

    /// <summary>Reads which FreeLLMAPI release the checkout is at; after start, a pull or a settings change.</summary>
    private void ResolveUpstream()
    {
        string? version = Locator.IsRepo(_settings.RepoPath) ? Locator.UpstreamVersion(_settings.RepoPath) : null;
        if (version != _upstreamVersion && version != null) Log($"FreeLLMAPI {version}");
        _upstreamVersion = version;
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
            // For the Server tab's status display.
            _apiMs = alive ? await ServerController.ProbeApiAsync(CurrentPort) : null;
            _internet = NetworkStatus.Internet();
            ApplyState(
                Busy ? ServerState.Busy
                : ServiceMode ? ServiceState(alive)
                : _server.IsRunning ? (alive ? ServerState.Running : ServerState.Starting)
                : alive ? ServerState.External
                : _crashCode != null ? ServerState.Crashed
                : ServerState.Stopped);
            await SyncAccountAsync(alive);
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
            UpstreamVersion: _upstreamVersion,
            LatestVersion: _latestVersion,
            UpdateBehind: _behind,
            UpdateCheckedAt: _updateCheckedAt,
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
            ApiMs: _apiMs,
            Internet: _internet,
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
            ServiceOutdated: ServiceOutdated(),
            // Read without creating the service: OpenCode starts only when the Code pane is first shown.
            Agent: (_codeService?.Agent.State ?? AgentState.Stopped).ToString().ToLowerInvariant(),
            AgentError: _codeService?.Agent.Error);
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
