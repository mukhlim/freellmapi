using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using FreeLLMAPI.Launcher;

namespace FreeLLMAPI.Service;

internal static class Program
{
    private static int Main(string[] args)
    {
        // With arguments, the launcher is asking for an elevated install or uninstall.
        if (args.Length > 0) return Setup.Run(args);
        ServiceBase.Run(new ServerService());
        return 0;
    }
}

/// <summary>
/// Runs FreeLLMAPI's node server as this service's child, in a kill-on-close job, with its
/// output in logs\server.log. Reports Running only once the server answers /api/ping, so the
/// launcher's Start returns with the server ready. If node dies later, the host exits without
/// reporting Stopped, and the SCM's recovery actions (sc failure) start it again.
/// </summary>
internal sealed class ServerService : ServiceBase
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(2);

    private Process? _node;
    private volatile bool _started;
    private volatile bool _stopping;
    private int _exiting;

    public ServerService()
    {
        ServiceName = ServiceLayout.Name;
        CanStop = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            Start();
        }
        catch (Exception error)
        {
            ServerLog.Write("[service] Failed to start server: " + error.Message);
            _stopping = true;
            KillNode();
            throw;
        }
    }

    protected override void OnStop() => StopNode("Server stopped.");

    protected override void OnShutdown() => StopNode("Windows shutdown; server stopped.");

    private void Start()
    {
        var config = ServiceConfig.Load()
            ?? throw new InvalidOperationException("service.json tidak ada atau corrupt. Reinstall service dari launcher.");
        string repo = config.RepoPath;
        if (!File.Exists(Path.Combine(repo, "server", "dist", "index.js")))
            throw new FileNotFoundException("FreeLLMAPI belum di-build (server\\dist\\index.js tidak ada). Klik Build di launcher.");
        if (!File.Exists(config.NodePath))
            throw new FileNotFoundException("node.exe not found: " + config.NodePath);
        // Our own health check would pass against it, and node would then fail with EADDRINUSE.
        if (Ping(config.Port))
            throw new InvalidOperationException($"Port {config.Port} sudah dipakai server lain.");

        bool production = EnvFile.HasEncryptionKey(repo)
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENCRYPTION_KEY"));
        var psi = new ProcessStartInfo(config.NodePath)
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(Path.Combine("server", "dist", "index.js"));
        // The same environment the launcher gives it (ServerController.Start); dotenv never
        // overrides variables that are already set, so these win over .env.
        psi.Environment["PORT"] = config.Port.ToString(CultureInfo.InvariantCulture);
        psi.Environment["HOST"] = config.Host;
        if (production) psi.Environment["NODE_ENV"] = "production";
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["FORCE_COLOR"] = "0";
        if (Path.GetDirectoryName(config.NodePath) is { } nodeDir)
            psi.Environment["PATH"] = nodeDir + Path.PathSeparator + psi.Environment["PATH"];

        ServerLog.Write($"[service] Starting server di {config.Host}:{config.Port} (account {ServiceLayout.Account}) …");
        if (!production)
            ServerLog.Write("[service] Warning: ENCRYPTION_KEY tidak ada di .env. Server pakai dev key otomatis (server\\data\\.encryption-key).");

        var node = new Process { StartInfo = psi, EnableRaisingEvents = true };
        node.OutputDataReceived += (_, e) => { if (e.Data != null) ServerLog.Write(e.Data); };
        node.ErrorDataReceived += (_, e) => { if (e.Data != null) ServerLog.Write(e.Data); };
        node.Exited += (_, _) => OnNodeExited(node);
        node.Start();
        ChildProcessJob.Add(node);
        node.BeginOutputReadLine();
        node.BeginErrorReadLine();
        _node = node;

        WaitHealthy(node, config.Port);
        _started = true;
        // Exited may have fired between the health check and _started.
        if (node.HasExited) OnNodeExited(node);
        GrantUserAccess(config);
        ServerLog.Write("[service] Server ready.");
    }

    /// <summary>Waits for /api/ping, asking the SCM for more time as it goes (its default is 30 s).</summary>
    private void WaitHealthy(Process node, int port)
    {
        var deadline = DateTime.UtcNow + StartLimit;
        while (true)
        {
            RequestAdditionalTime(15_000);
            var step = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < step)
            {
                if (node.HasExited)
                    throw new InvalidOperationException($"node crash saat starting (exit code {node.ExitCode}). Cek log di atas.");
                if (Ping(port)) return;
                if (DateTime.UtcNow > deadline)
                    throw new System.TimeoutException($"Server timeout: tidak respond dalam {StartLimit.TotalMinutes:0} menit.");
                Thread.Sleep(500);
            }
        }
    }

    private static bool Ping(int port)
    {
        try
        {
            using var response = Http.GetAsync($"http://127.0.0.1:{port}/api/ping").GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// FreeLLMAPI restricts its database files to the account running the server (plus SYSTEM
    /// and Administrators) at every start, dropping inherited entries. Give the installing
    /// user an explicit entry back, which that restriction leaves alone, so the launcher reads
    /// the unified API key without elevation, as when it ran the server itself.
    /// </summary>
    private static void GrantUserAccess(ServiceConfig config)
    {
        string db = EnvFile.DatabasePath(config.RepoPath);
        foreach (string file in new[] { db, db + "-wal", db + "-shm" })
        {
            try
            {
                Acl.GrantFile(file, new SecurityIdentifier(config.UserSid), FileSystemRights.FullControl);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                ServerLog.Write($"[service] Warning: launcher mungkin tidak bisa read {Path.GetFileName(file)}: {error.Message}");
            }
        }
    }

    private void OnNodeExited(Process node)
    {
        if (!_started || _stopping || Interlocked.Exchange(ref _exiting, 1) == 1) return;
        int code;
        try { code = node.ExitCode; } catch (InvalidOperationException) { code = -1; }
        ServerLog.Write($"[service] Server crash (exit code {code}). Windows akan auto-restart.");
        // Ending without reporting Stopped counts as a failure, so the recovery actions apply.
        Environment.Exit(1);
    }

    private void StopNode(string message)
    {
        _stopping = true;
        KillNode();
        ServerLog.Write("[service] " + message);
    }

    // The server has no shutdown hook; SQLite (WAL) is safe to terminate — as in the launcher.
    private void KillNode()
    {
        var node = _node;
        if (node == null) return;
        try
        {
            if (node.HasExited) return;
            node.Kill(entireProcessTree: true);
            node.WaitForExit(10_000);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { /* Already gone. */ }
    }
}
