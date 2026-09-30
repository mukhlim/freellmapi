using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FreeLLMAPI.Launcher;

namespace FreeLLMAPI.Service;

/// <summary>
/// The launcher's elevated requests (ServiceClient.cs), run as
/// <c>FreeLLMAPI.Service.exe install --repo … --node … --port … --host … --user &lt;sid&gt; --result &lt;file&gt;</c>
/// or <c>uninstall --user &lt;sid&gt; --result &lt;file&gt;</c>. Both are idempotent, so "install"
/// also repairs and applies changed settings. Progress goes to logs\server.log, which the
/// launcher follows; the outcome goes to the result file.
/// </summary>
internal static class Setup
{
    private static readonly TimeSpan StopLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(3);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    // Nothing is logged until the data folder is known to be ours (see SecureDataDir).
    private static bool _logReady;

    public static int Run(string[] args)
    {
        string? resultPath = Option(args, "--result");
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Service setup butuh admin rights.");
            var user = new SecurityIdentifier(Required(args, "--user"));
            string message = args[0] switch
            {
                "install" => Install(new ServiceConfig(
                    Path.GetFullPath(Required(args, "--repo")),
                    Path.GetFullPath(Required(args, "--node")),
                    int.Parse(Required(args, "--port"), CultureInfo.InvariantCulture),
                    Required(args, "--host"),
                    user.Value)),
                "uninstall" => Uninstall(user),
                _ => throw new ArgumentException("Unknown command: " + args[0]),
            };
            Report(resultPath, true, message);
            return 0;
        }
        catch (Exception error)
        {
            Log("Failed: " + error.Message);
            Report(resultPath, false, error.Message);
            return 1;
        }
    }

    // ───────────────────────────── Install ─────────────────────────────

    private static string Install(ServiceConfig config)
    {
        Validate(config);
        var service = ServiceLayout.Sid;
        var user = new SecurityIdentifier(config.UserSid);
        SecureDataDir(user);
        Log($"Installing service {ServiceLayout.Name} (account {ServiceLayout.Account}) …");

        var previous = ServiceConfig.Load();
        bool exists = ScmService.Query() != null;
        if (exists)
        {
            Log("Stopping service …");
            ScmService.StopAsync(StopLimit).GetAwaiter().GetResult();
        }

        CopyBinary();
        Configure(exists, user);

        if (previous != null)
        {
            if (!SamePath(previous.RepoPath, config.RepoPath)) RevokeRepo(previous.RepoPath, service);
            if (!SamePath(Path.GetDirectoryName(previous.NodePath), Path.GetDirectoryName(config.NodePath))) RevokeNode(previous.NodePath, service);
        }
        GrantRepo(config, service, user);

        File.Delete(ServiceLayout.ConfigPath); // Written fresh, never through whatever was there.
        config.Save();

        Log("Starting service …");
        try
        {
            ScmService.StartAsync(StartLimit).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException)
        {
            throw new InvalidOperationException("Service ter-install, tapi gagal start: " + error.Message);
        }
        Log("Service installed dan running.");
        return "Server sekarang running sebagai Windows service. Launcher boleh di-close atau di-update; server tetap running, "
            + "dan auto-start saat Windows boot.";
    }

    private static void Validate(ServiceConfig config)
    {
        if (!File.Exists(Path.Combine(config.RepoPath, "package.json")) || !File.Exists(Path.Combine(config.RepoPath, "server", "package.json")))
            throw new ArgumentException("Folder itu bukan folder FreeLLMAPI: " + config.RepoPath);
        if (!File.Exists(config.NodePath) || !Path.GetFileName(config.NodePath).Equals("node.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("node.exe not found: " + config.NodePath);
        if (config.Port is < 1 or > 65535)
            throw new ArgumentException("Port harus antara 1 dan 65535.");
        if (config.Host is not ("127.0.0.1" or "0.0.0.0"))
            throw new ArgumentException("Unknown host: " + config.Host);
    }

    /// <summary>
    /// Only SYSTEM and Administrators may change the configuration; the service and the
    /// installing user may read it, and the service writes only logs\. ProgramData lets any
    /// user create folders, so one this setup did not make is removed first: it could hold
    /// links that send the elevated writes below somewhere else.
    /// </summary>
    private static void SecureDataDir(SecurityIdentifier user)
    {
        var dir = new DirectoryInfo(ServiceLayout.DataDir);
        if (dir.Exists && !OwnedByAdministrators(dir)) dir.Delete(recursive: true);
        dir.Create();

        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(LocalSystem, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(ServiceLayout.Sid, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);

        Directory.CreateDirectory(ServiceLayout.LogsDir);
        Acl.GrantFolder(ServiceLayout.LogsDir, ServiceLayout.Sid, FileSystemRights.Modify);
        _logReady = true;
    }

    private static bool OwnedByAdministrators(DirectoryInfo dir)
    {
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        var owner = dir.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner != null && (owner.Equals(Administrators) || owner.Equals(LocalSystem));
    }

    private static void CopyBinary()
    {
        string self = Environment.ProcessPath ?? throw new InvalidOperationException("Path FreeLLMAPI.Service.exe tidak diketahui.");
        if (SamePath(self, ServiceLayout.InstalledExe)) return;
        var dir = Directory.CreateDirectory(ServiceLayout.InstallDir);
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Folder service adalah symlink atau junction: " + dir.FullName);
        File.Copy(self, ServiceLayout.InstalledExe, overwrite: true);
    }

    private static void Configure(bool exists, SecurityIdentifier user)
    {
        string name = ServiceLayout.Name;
        string binPath = $"\"{ServiceLayout.InstalledExe}\"";
        // A virtual account needs the service's SID type set first, so a new service starts
        // out as LocalService and switches over once that is done. No "password=": even an
        // empty one fails for a virtual account (error 1057).
        if (!exists)
            Sc("create", name, "binPath=", binPath, "start=", "auto", "obj=", @"NT AUTHORITY\LocalService", "DisplayName=", ServiceLayout.DisplayName);
        Sc("sidtype", name, "unrestricted");
        Sc("config", name, "binPath=", binPath, "start=", "auto", "obj=", ServiceLayout.Account, "DisplayName=", ServiceLayout.DisplayName);
        Sc("description", name, "Server FreeLLMAPI (node), di-manage oleh FreeLLMAPI Launcher. Tetap running tanpa launcher.");
        // A crash restarts it after 5 s, 15 s, then every minute; the count resets after a day.
        // failureflag: a failed start counts too, so one at boot (port taken, say) is retried.
        Sc("failure", name, "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000");
        Sc("failureflag", name, "1");
        // Only the privilege everything needs. A service account otherwise holds
        // SeImpersonatePrivilege, a known path to SYSTEM — and this one runs code from a
        // folder the user can change without elevation.
        Sc("privs", name, "SeChangeNotifyPrivilege");
        // Windows' default service DACL, plus start/stop/query for the installing user so the
        // launcher controls the server without elevation.
        Sc("sdset", name,
            "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)"
            + $"(A;;CCLCSWRPWPDTLOCRRC;;;{user.Value})");
    }

    /// <summary>
    /// The service reads the whole checkout (code, node_modules, .env) and owns the database
    /// folder. FreeLLMAPI restricts that folder to the account running the server (plus SYSTEM
    /// and Administrators) at every start; the user's explicit entries survive it, so the
    /// launcher can still read the unified API key.
    /// </summary>
    private static void GrantRepo(ServiceConfig config, SecurityIdentifier service, SecurityIdentifier user)
    {
        if (!Acl.CoversFolder(config.RepoPath, service, FileSystemRights.ReadAndExecute))
        {
            Log("Grant read access folder FreeLLMAPI ke service (sekali saja, bisa sampai 1 menit) …");
            Acl.GrantFolder(config.RepoPath, service, FileSystemRights.ReadAndExecute);
        }

        Log("Set permission folder database …");
        Directory.CreateDirectory(Path.GetDirectoryName(EnvFile.DatabasePath(config.RepoPath))!);
        foreach (var sid in new[] { service, user }) ForData(config.RepoPath, sid, Acl.GrantTree, Acl.GrantFolder, Acl.GrantFile);

        // A node.exe outside Program Files (nvm and the like) sits where the service may not read.
        string nodeDir = Path.GetDirectoryName(config.NodePath)!;
        if (!UnderSystemFolders(nodeDir)) Acl.GrantFolder(nodeDir, service, FileSystemRights.ReadAndExecute);
    }

    private static void RevokeRepo(string repo, SecurityIdentifier service)
    {
        if (!Directory.Exists(repo)) return;
        Log("Revoke permission service dari " + repo + " …");
        Acl.RevokeFolder(repo, service);
        ForData(repo, service, (dir, sid, _) => Acl.RevokeTree(dir, sid), (dir, sid, _) => Acl.RevokeFolder(dir, sid), (file, sid, _) => Acl.RevokeFile(file, sid));
    }

    private static void RevokeNode(string nodePath, SecurityIdentifier service)
    {
        string? nodeDir = Path.GetDirectoryName(nodePath);
        if (nodeDir != null && !UnderSystemFolders(nodeDir)) Acl.RevokeFolder(nodeDir, service);
    }

    /// <summary>
    /// The default server\data is FreeLLMAPI's own, so all of it. A FREEAPI_DB_PATH folder may
    /// be shared with anything, so only the folder's own entry and the database files.
    /// </summary>
    private static void ForData(string repo, SecurityIdentifier sid,
        Action<string, SecurityIdentifier, FileSystemRights> tree,
        Action<string, SecurityIdentifier, FileSystemRights> folder,
        Action<string, SecurityIdentifier, FileSystemRights> file)
    {
        const FileSystemRights rights = FileSystemRights.FullControl;
        string db = EnvFile.DatabasePath(repo);
        string data = Path.GetDirectoryName(db)!;
        if (!Directory.Exists(data)) return;
        if (SamePath(data, Path.Combine(repo, "server", "data")))
        {
            tree(data, sid, rights);
            return;
        }
        folder(data, sid, rights);
        foreach (string path in new[] { db, db + "-wal", db + "-shm" }) file(path, sid, rights);
    }

    // ───────────────────────────── Uninstall ─────────────────────────────

    private static string Uninstall(SecurityIdentifier user)
    {
        var dataDir = new DirectoryInfo(ServiceLayout.DataDir);
        _logReady = dataDir.Exists && OwnedByAdministrators(dataDir);
        var config = _logReady ? ServiceConfig.Load() : null;
        Log("Uninstalling service …");

        if (ScmService.Query() != null)
        {
            Log("Stopping service …");
            ScmService.StopAsync(StopLimit).GetAwaiter().GetResult();
        }
        if (config != null)
        {
            RevokeRepo(config.RepoPath, ServiceLayout.Sid);
            RevokeNode(config.NodePath, ServiceLayout.Sid);
        }
        if (ScmService.Query() != null) Sc("delete", ServiceLayout.Name);

        _logReady = false;
        string? self = Environment.ProcessPath;
        if (self == null || !SamePath(Path.GetDirectoryName(self), ServiceLayout.InstallDir)) DeleteQuietly(ServiceLayout.InstallDir);
        if (dataDir.Exists && OwnedByAdministrators(dataDir)) DeleteQuietly(ServiceLayout.DataDir);
        return "Service di-uninstall. Server kembali di-run oleh launcher, dan ikut stop saat launcher exit.";
    }

    /// <summary>The launcher may be reading the log at that moment; give it a few tries.</summary>
    private static void DeleteQuietly(string dir)
    {
        for (int attempt = 0; attempt < 5 && Directory.Exists(dir); attempt++)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Thread.Sleep(400); }
        }
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    private static string Sc(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new IOException("sc.exe tidak bisa di-run.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill();
            throw new TimeoutException($"sc {args[0]} timeout.");
        }
        string output = (stdout.Result + " " + stderr.Result).Trim();
        if (process.ExitCode != 0) throw new IOException($"sc {args[0]} failed ({process.ExitCode}): {output}");
        return output;
    }

    private static bool UnderSystemFolders(string dir) =>
        new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows }
            .Select(Environment.GetFolderPath)
            .Any(root => root.Length > 0 && Path.GetFullPath(dir).StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static bool SamePath(string? a, string? b) =>
        a != null && b != null
        && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static void Log(string text)
    {
        if (_logReady) ServerLog.Write("[setup] " + text);
    }

    private static string? Option(string[] args, string name)
    {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string Required(string[] args, string name) =>
        Option(args, name) is { Length: > 0 } value ? value : throw new ArgumentException($"Argument {name} tidak ada.");

    private static void Report(string? path, bool ok, string message)
    {
        if (path == null) return;
        try { File.WriteAllText(path, JsonSerializer.Serialize(new { ok, message })); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
