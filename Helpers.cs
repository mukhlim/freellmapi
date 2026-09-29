using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace FreeLLMAPI.Launcher;

/// <summary>Finds the FreeLLMAPI checkout and the Node.js binary.</summary>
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

    /// <summary>FreeLLMAPI's engines field: node &gt;=20.18.0 &lt;25.0.0.</summary>
    public static bool IsSupportedNode(string version) =>
        Version.TryParse(version, out var v) && v >= new Version(20, 18, 0) && v < new Version(25, 0, 0);
}

/// <summary>Reads and bootstraps the repo's .env file.</summary>
internal static class EnvFile
{
    public static string PathIn(string repo) => Path.Combine(repo, ".env");

    public static string? ReadValue(string repo, string key)
    {
        var file = PathIn(repo);
        if (!File.Exists(file)) return null;
        var pattern = new Regex($@"^\s*{Regex.Escape(key)}\s*=\s*(.*?)\s*$");
        foreach (var line in File.ReadLines(file))
        {
            var m = pattern.Match(line);
            if (m.Success) return m.Groups[1].Value.Trim('"', '\'');
        }
        return null;
    }

    public static int? ReadPort(string repo) =>
        int.TryParse(ReadValue(repo, "PORT"), out int port) && port is > 0 and < 65536 ? port : null;

    public static bool HasEncryptionKey(string repo) =>
        ReadValue(repo, "ENCRYPTION_KEY") is { Length: 64 } key && key.All(Uri.IsHexDigit);

    /// <summary>
    /// Creates .env with a fresh ENCRYPTION_KEY, but only for a brand-new install
    /// (no .env and no database yet). An existing database may already be encrypted
    /// with a different key, and a new one would make its provider keys unreadable.
    /// </summary>
    public static bool CreateForFreshInstall(string repo, int port)
    {
        if (File.Exists(PathIn(repo))) return false;
        if (File.Exists(Path.Combine(repo, "server", "data", "freeapi.db"))) return false;

        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        File.WriteAllText(PathIn(repo), $"ENCRYPTION_KEY={key}\nPORT={port}\n");
        return true;
    }
}

/// <summary>Reads FreeLLMAPI's own SQLite database (read-only).</summary>
internal static class FreeLlmDatabase
{
    /// <summary>
    /// server/data/freeapi.db, or FREEAPI_DB_PATH from .env — which the server resolves
    /// against its working directory, the repo root when the launcher starts it.
    /// </summary>
    public static string PathIn(string repo) =>
        EnvFile.ReadValue(repo, "FREEAPI_DB_PATH") is { Length: > 0 } custom
            ? Path.GetFullPath(custom, repo)
            : Path.Combine(repo, "server", "data", "freeapi.db");

    /// <summary>
    /// The unified API key clients authenticate with. The server keeps it in plain text in
    /// its settings table (db/index.ts getUnifiedApiKey), so it is read fresh each time and
    /// a key regenerated in the dashboard shows up at once.
    /// </summary>
    public static string? ReadUnifiedKey(string repo)
    {
        string path = PathIn(repo);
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
        query.CommandText = "SELECT value FROM settings WHERE key = 'unified_api_key'";
        return query.ExecuteScalar() as string;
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
        link.Description = "Jalankan dan kelola server FreeLLMAPI";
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
