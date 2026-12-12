using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace FreeLLMAPI.Launcher;

/// <summary>Finds the FreeLLMAPI checkout and the Node.js and Bun binaries.</summary>
internal static class Locator
{
    public static bool IsRepo(string? dir) =>
        !string.IsNullOrWhiteSpace(dir)
        && File.Exists(Path.Combine(dir, "package.json"))
        && File.Exists(Path.Combine(dir, "server", "package.json"));

    public static bool IsBuilt(string repo) =>
        File.Exists(Path.Combine(repo, "server", "dist", "index.js"))
        && File.Exists(Path.Combine(repo, "client", "dist", "index.html"));

    public static bool HasDependencies(string repo) =>
        Directory.Exists(Path.Combine(repo, "node_modules"));

    /// <summary>Walks up from <paramref name="start"/> looking for the monorepo root.</summary>
    public static string? FindRepoFrom(string start)
    {
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        {
            if (IsRepo(dir.FullName)) return dir.FullName;
        }
        return null;
    }

    public static string? FindNode(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? configured : null;

        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var candidates = pathDirs.Select(d => Path.Combine(d.Trim('"'), "node.exe"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe"));
        if (Environment.GetEnvironmentVariable("NVM_SYMLINK") is { Length: > 0 } nvm)
            candidates = candidates.Append(Path.Combine(nvm, "node.exe"));

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>bun.exe from PATH or Bun's own install folder; null when Bun isn't installed.</summary>
    public static string? FindBun()
    {
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        // Bun's installer adds its folder to the user's PATH, which a launcher started earlier hasn't seen.
        string bunHome = Environment.GetEnvironmentVariable("BUN_INSTALL") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bun");
        return pathDirs.Select(d => Path.Combine(d.Trim('"'), "bun.exe"))
            .Append(Path.Combine(bunHome, "bin", "bun.exe"))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>Returns e.g. "22.23.2", or null if node could not be run.</summary>
    public static string? NodeVersion(string nodePath)
    {
        try
        {
            var psi = new ProcessStartInfo(nodePath, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
            return output.TrimStart('v');
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The FreeLLMAPI release <paramref name="rev"/> is at, from its git tags: "v0.16.27" on a
    /// release, "v0.16.27+1" one commit past it. Null when it is no git clone or has no tags.
    /// </summary>
    public static string? UpstreamVersion(string repo, string rev = "HEAD")
    {
        if (!Directory.Exists(Path.Combine(repo, ".git"))) return null;
        var (code, output) = Git(repo, $"describe --tags --long --match v* {rev}");
        if (code != 0) return null;
        // "v0.16.27-1-ge03d74d9": tag, commits past it, abbreviated hash.
        var match = System.Text.RegularExpressions.Regex.Match(output, @"^(.+)-(\d+)-g[0-9a-f]+$");
        if (!match.Success) return null;
        return match.Groups[2].Value == "0" ? match.Groups[1].Value : $"{match.Groups[1].Value}+{match.Groups[2].Value}";
    }

    /// <summary>How many commits upstream's branch (<c>@{u}</c>) has that the checkout lacks, as of the last fetch; null when unknown.</summary>
    public static int? CommitsBehind(string repo)
    {
        var (code, output) = Git(repo, "rev-list --count HEAD..@{u}");
        return code == 0 && int.TryParse(output, out int n) ? n : null;
    }

    /// <summary>
    /// Runs git quietly (nothing reaches the log) and returns its exit code and trimmed stdout.
    /// Never prompts for credentials; gives up after <paramref name="timeoutMs"/>.
    /// </summary>
    public static (int Code, string Output) Git(string repo, string arguments, int timeoutMs = 10_000)
    {
        try
        {
            var psi = new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (-1, "");
            }
            p.WaitForExit(); // Lets the redirected streams finish.
            _ = stderr.Result;
            return (p.ExitCode, stdout.Result.Trim());
        }
        catch (Exception)
        {
            return (-1, "");
        }
    }

    /// <summary>FreeLLMAPI's engines field: node &gt;=20.18.0 &lt;25.0.0.</summary>
    public static bool IsSupportedNode(string version) =>
        Version.TryParse(version, out var v) && v >= new Version(20, 18, 0) && v < new Version(27, 0, 0);
}

/// <summary>Reads FreeLLMAPI's own SQLite database (read-only).</summary>
internal static class FreeLlmDatabase
{
    /// <summary>
    /// The unified API key clients authenticate with. The server keeps it in plain text in
    /// its settings table (db/index.ts getUnifiedApiKey), so it is read fresh each time and
    /// a key regenerated in the dashboard shows up at once.
    /// </summary>
    public static string? ReadUnifiedKey(string repo) =>
        Scalar(repo, "SELECT value FROM settings WHERE key = 'unified_api_key'");

    /// <summary>
    /// The dashboard account's email (FreeLLMAPI has one account), or null before the first
    /// sign-up. <see cref="DashboardLoginGuard"/> fills the Sign in form with it.
    /// </summary>
    public static string? ReadAccountEmail(string repo) =>
        Scalar(repo, "SELECT email FROM users ORDER BY id LIMIT 1");

    /// <summary>When the session for a dashboard token runs out on the server, or null if the server has no such session.</summary>
    public static DateTimeOffset? SessionExpiry(string repo, string token)
    {
        string path = EnvFile.DatabasePath(repo);
        if (!File.Exists(path)) return null;
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var db = new SqliteConnection(connection.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT expires_at_ms FROM sessions WHERE token_hash = $hash";
        query.Parameters.AddWithValue("$hash", DashboardSession.TokenHash(token));
        return query.ExecuteScalar() is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    private static string? Scalar(string repo, string sql)
    {
        string path = EnvFile.DatabasePath(repo);
        if (!File.Exists(path)) return null;
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false, // Never keep a handle on the server's database file.
        };
        using var db = new SqliteConnection(connection.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = sql;
        return query.ExecuteScalar() as string;
    }
}

/// <summary>
/// Whether Windows sees an internet connection (Network List Manager, the same signal as the
/// taskbar's network icon). Sends no traffic of its own.
/// </summary>
internal static class NetworkStatus
{
    private static readonly Type? ListManagerType = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
    private static dynamic? _listManager;

    /// <summary>True online, false offline, null when it cannot tell.</summary>
    public static bool? Internet()
    {
        try
        {
            _listManager ??= ListManagerType == null ? null : Activator.CreateInstance(ListManagerType);
            if (_listManager != null) return (bool)_listManager.IsConnectedToInternet;
        }
        catch (Exception)
        {
            _listManager = null;
        }
        try { return NetworkInterface.GetIsNetworkAvailable() ? (bool?)null : false; }
        catch (NetworkInformationException) { return null; }
    }
}

/// <summary>Per-user "start at Windows login" entry (HKCU Run key).</summary>
internal static class RunAtLogin
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "FreeLLMAPI Launcher";

    private static string Command => $"\"{Environment.ProcessPath}\" --minimized";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value
            && value.Equals(Command, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, Command);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

internal static class Shell
{
    public static void Open(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    public static void CreateDesktopShortcut()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string exe = Environment.ProcessPath!;
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell tidak tersedia.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic link = shell.CreateShortcut(Path.Combine(desktop, "FreeLLMAPI Launcher.lnk"));
        link.TargetPath = exe;
        link.WorkingDirectory = Path.GetDirectoryName(exe);
        link.IconLocation = exe + ",0";
        link.Description = "Start dan manage server FreeLLMAPI";
        link.Save();
    }

    /// <summary>First IPv4 address of an active, non-virtual-looking LAN adapter.</summary>
    public static string? LanAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    && n.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .FirstOrDefault();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }
}
