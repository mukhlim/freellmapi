using System.ComponentModel;

namespace FreeLLMAPI.Launcher;

// The Windows service. Once it is installed the SCM owns the server: the launcher starts and
// stops it there, follows its log file, and leaves it running when the launcher exits or is
// rebuilt. Without it the launcher runs node itself (ServerController), as before.
internal sealed partial class MainForm
{
    private static readonly TimeSpan ServiceStartLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ServiceStopLimit = TimeSpan.FromMinutes(1);

    private ScmStatus? _service;           // Null: not installed.
    private ServiceConfig? _serviceConfig; // What the installed service runs.
    private string? _bundledServiceHash;   // FreeLLMAPI.Service.exe next to this exe.
    private string? _installedServiceHash; // Its copy in Program Files.
    private bool _serviceSetupRunning;
    private bool _serviceQueryFailed;
    private readonly ServiceLogTail _serviceLog;

    private bool ServiceMode => _service != null;

    private bool ServerRunning => _service is { } service
        ? service.State is ScmState.Running or ScmState.StartPending or ScmState.ContinuePending
        : _server.IsRunning;

    /// <summary>Reads the service's state and configuration; part of every state refresh.</summary>
    private void RefreshService()
    {
        bool wasInstalled = ServiceMode;
        try
        {
            _service = ScmService.Query();
            _serviceQueryFailed = false;
        }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException)
        {
            if (!_serviceQueryFailed) Log("Service status tidak terbaca: " + error.Message);
            _serviceQueryFailed = true;
            return;
        }
        _serviceConfig = ServiceMode ? ServiceConfig.Load() : null;
        if (ServiceMode != wasInstalled) _installedServiceHash = ServiceSetup.FileHash(ServiceLayout.InstalledExe);
        _serviceLog.SetEnabled(ServiceMode || _serviceSetupRunning);
    }

    private ServerState ServiceState(bool alive)
    {
        var service = _service!.Value;
        _crashCode = service.Failed ? service.ExitCode : null;
        return service.State switch
        {
            ScmState.Running => alive ? ServerState.Running : ServerState.Starting,
            ScmState.StartPending or ScmState.ContinuePending => ServerState.Starting,
            ScmState.StopPending => ServerState.Stopped,
            ScmState.Stopped when _crashCode != null => ServerState.Crashed,
            _ => alive ? ServerState.External : ServerState.Stopped,
        };
    }

    /// <summary>Why the installed service does not match what the launcher would install now, or null.</summary>
    private string? ServiceOutdated()
    {
        if (!ServiceMode) return null;
        if (_serviceConfig is not { } config) return "Service config tidak terbaca.";
        if (_bundledServiceHash != null && _bundledServiceHash != _installedServiceHash)
            return "Launcher membawa service version yang lebih baru.";
        bool same = SamePath(config.RepoPath, _settings.RepoPath)
            && (_nodePath == null || SamePath(config.NodePath, _nodePath))
            && config.Port == _settings.Port
            && config.Host == _settings.Host;
        return same ? null : "Settings berubah dan belum di-apply ke service.";
    }

    private async Task<OpResult> StartServiceAsync()
    {
        _crashCode = null;
        Log("Starting service …");
        try
        {
            await ScmService.StartAsync(ServiceStartLimit);
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or UnauthorizedAccessException or Win32Exception)
        {
            RefreshService();
            await RefreshStateAsync();
            return OpResult.Fail(error.Message);
        }
        RefreshService();
        await RefreshStateAsync();
        return OpResult.Success;
    }

    private async Task<OpResult> StopServiceAsync()
    {
        Log("Stopping service …");
        try
        {
            await ScmService.StopAsync(ServiceStopLimit);
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or UnauthorizedAccessException or Win32Exception)
        {
            RefreshService();
            await RefreshStateAsync();
            return OpResult.Fail(error.Message);
        }
        Log("Service stopped.");
        RefreshService();
        await RefreshStateAsync();
        return OpResult.Success;
    }

    private void OnServiceCrashed()
    {
        Log($"Service crash (exit code {_crashCode}). Windows akan auto-restart; cek log di atas.");
        ShowLog(true);
        if (!Visible)
            _tray.ShowBalloonTip(5000, "Server FreeLLMAPI crash", "Windows akan auto-restart. Buka launcher untuk cek log.", ToolTipIcon.Error);
    }

    // ───────────────────────────── Install, update, remove ─────────────────────────────

    /// <summary>Installs the service, or (installed already) updates it to this launcher's host and settings.</summary>
    internal OpResult StartServiceInstall() => StartOperation(ServiceMode ? "Update service" : "Install service", async () =>
    {
        string repo = _settings.RepoPath;
        if (!File.Exists(ServiceSetup.BundledExe))
            return OpResult.Fail($"{ServiceLayout.ExeName} tidak ada di samping launcher. Publish ulang launcher.");
        if (_nodePath == null || _nodeVersion == null)
            return OpResult.Fail("Node.js not found. Set path node.exe di Settings.");
        if (!Locator.IsSupportedNode(_nodeVersion))
            return OpResult.Fail($"Node v{_nodeVersion} not supported oleh FreeLLMAPI. Butuh version >=20.18 dan <27 (recommended 22 LTS).");
        if (!Locator.HasDependencies(repo) || !Locator.IsBuilt(repo))
            return OpResult.Fail("FreeLLMAPI belum di-install atau di-build. Klik Build dulu.");
        if (EnvFile.CreateForFreshInstall(repo, _settings.Port))
            Log("Membuat .env baru dengan ENCRYPTION_KEY random. Backup file ini bersama server\\data.");

        bool ownWasRunning = _server.IsRunning;
        if (ownWasRunning)
        {
            Log("Stopping server launcher; setelah ini service yang run server …");
            await _server.StopAsync();
        }
        Log("Requesting admin rights (UAC) …");
        var result = await RunServiceSetupAsync(ServiceSetup.BundledExe, "install",
            "--repo", repo,
            "--node", _nodePath,
            "--port", _settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--host", _settings.Host,
            "--user", ServiceSetup.UserSid);
        if (!result.Ok && ownWasRunning && !ServiceMode)
        {
            Log("Starting server launcher lagi …");
            await StartServerCoreAsync();
        }
        return result;
    });

    internal OpResult StartServiceUninstall()
    {
        if (!ServiceMode) return OpResult.Fail("Service not installed.");
        return StartOperation("Uninstall service", async () =>
        {
            // The copy in Program Files when this launcher has none; it cannot delete itself.
            string exe = File.Exists(ServiceSetup.BundledExe) ? ServiceSetup.BundledExe : ServiceLayout.InstalledExe;
            bool wasRunning = ServerRunning;
            Log("Requesting admin rights (UAC) …");
            var result = await RunServiceSetupAsync(exe, "uninstall", "--user", ServiceSetup.UserSid);
            if (!result.Ok || ServiceMode) return result;
            Log("Service di-uninstall; server kembali di-run oleh launcher.");
            if (wasRunning)
            {
                var start = await StartServerCoreAsync();
                if (!start.Ok) return start;
            }
            return result;
        });
    }

    private async Task<OpResult> RunServiceSetupAsync(string exe, params string[] args)
    {
        _serviceSetupRunning = true;
        _serviceLog.SetEnabled(true); // The setup reports its progress in the service log.
        try
        {
            return await ServiceSetup.RunElevatedAsync(exe, args);
        }
        finally
        {
            _serviceSetupRunning = false;
            _installedServiceHash = ServiceSetup.FileHash(ServiceLayout.InstalledExe);
            RefreshService();
        }
    }

    private static bool SamePath(string a, string b) =>
        string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)
            ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            : string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase);
}
