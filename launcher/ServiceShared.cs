using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FreeLLMAPI.Launcher;

// Compiled into both the launcher and the service host (Service/FreeLLMAPI.Service.csproj).

/// <summary>What the Windows service is called and where its files live.</summary>
internal static class ServiceLayout
{
    public const string Name = "FreeLLMAPI";
    public const string DisplayName = "FreeLLMAPI Server";
    public const string ExeName = "FreeLLMAPI.Service.exe";

    /// <summary>Program Files, so only administrators can replace the binary the service runs.</summary>
    public static string InstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FreeLLMAPI Service");

    public static string InstalledExe => Path.Combine(InstallDir, ExeName);

    /// <summary>
    /// service.json, written only by the elevated setup, and logs\, the one folder here the
    /// service may write. The service account and the installing user can read the rest.
    /// </summary>
    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FreeLLMAPI Service");

    public static string ConfigPath => Path.Combine(DataDir, "service.json");
    public static string LogsDir => Path.Combine(DataDir, "logs");
    public static string LogPath => Path.Combine(LogsDir, "server.log");

    /// <summary>
    /// The virtual account NT SERVICE\FreeLLMAPI. A service SID is derived from the service
    /// name (SHA-1 of the upper-case name), so it is known before the service exists and
    /// after it is deleted — unlike a name lookup, which fails in both cases.
    /// </summary>
    public static SecurityIdentifier Sid { get; } = ServiceSid(Name);

    public static string Account => @"NT SERVICE\" + Name;

    private static SecurityIdentifier ServiceSid(string name)
    {
        byte[] hash = SHA1.HashData(Encoding.Unicode.GetBytes(name.ToUpperInvariant()));
        var parts = Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4).ToString(CultureInfo.InvariantCulture));
        return new SecurityIdentifier("S-1-5-80-" + string.Join('-', parts));
    }
}

/// <summary>
/// What the service runs, with absolute paths: written by the elevated setup from the
/// launcher's settings, read by the service host at every start. <c>UserSid</c> is the user
/// who installed it, who keeps access to FreeLLMAPI's database (ServerService.GrantUserAccess).
/// </summary>
internal sealed record ServiceConfig(string RepoPath, string NodePath, int Port, string Host, string UserSid)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Null when the file is missing or unreadable.</summary>
    public static ServiceConfig? Load()
    {
        try
        {
            return File.Exists(ServiceLayout.ConfigPath)
                ? JsonSerializer.Deserialize<ServiceConfig>(File.ReadAllText(ServiceLayout.ConfigPath))
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save() => File.WriteAllText(ServiceLayout.ConfigPath, JsonSerializer.Serialize(this, JsonOptions));
}

/// <summary>The service host's log: one entry per line, "&lt;ISO-8601 time&gt; &lt;text&gt;".</summary>
internal static class ServiceLogFormat
{
    public static string Format(DateTimeOffset time, string text) => time.ToString("O", CultureInfo.InvariantCulture) + " " + text;

    public static (DateTimeOffset Time, string Text) Parse(string line)
    {
        int space = line.IndexOf(' ');
        return space > 0 && DateTimeOffset.TryParseExact(line[..space], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? (time, line[(space + 1)..])
            : (DateTimeOffset.Now, line);
    }
}

internal enum ScmState { Stopped = 1, StartPending, StopPending, Running, ContinuePending, PausePending, Paused }

/// <summary>A service's state, and the exit code it last stopped with (0 for a clean stop).</summary>
internal readonly record struct ScmStatus(ScmState State, int ExitCode)
{
    private const int ErrorServiceNeverStarted = 1077;

    /// <summary>Stopped by an error. A service not started since boot reports 1077, which is none.</summary>
    public bool Failed => State == ScmState.Stopped && ExitCode is not (0 or ErrorServiceNeverStarted);
}

/// <summary>
/// The FreeLLMAPI service through the Service Control Manager. Each call opens the service
/// with only the access it needs, so the user the setup granted start/stop rights can use it
/// without elevation.
/// </summary>
internal static class ScmService
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceControlStop = 1;

    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceSpecificError = 1066;

    /// <summary>Null when the service is not installed.</summary>
    public static ScmStatus? Query()
    {
        using var service = Open(ServiceQueryStatus);
        if (service == null) return null;
        if (!QueryServiceStatus(service, out var status)) throw Failure(Marshal.GetLastWin32Error());
        int code = status.Win32ExitCode == ErrorServiceSpecificError ? (int)status.ServiceSpecificExitCode : (int)status.Win32ExitCode;
        return new ScmStatus((ScmState)status.CurrentState, code);
    }

    /// <summary>
    /// Returns once the service is Running, which the host reports only after the server
    /// answered its health check; fails as soon as it stops again instead of waiting it out.
    /// </summary>
    public static async Task StartAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var status = await WaitWhileAsync(ScmState.StopPending, deadline);
        if (status.State == ScmState.Running) return;
        if (status.State != ScmState.StartPending)
        {
            using var service = Open(ServiceStart) ?? throw NotInstalled();
            if (!StartServiceW(service, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() is var error && error != ErrorServiceAlreadyRunning)
                throw Failure(error);
        }
        status = await WaitWhileAsync(ScmState.StartPending, deadline);
        if (status.State == ScmState.Running) return;
        throw new InvalidOperationException(status.State == ScmState.Stopped
            ? $"Service gagal start (exit code {status.ExitCode}). Cek log untuk penyebabnya."
            : $"Service tidak running (status {status.State}).");
    }

    public static async Task StopAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        // A starting service cannot take Stop (error 1061): let it finish starting, or fail, first.
        var status = await WaitWhileAsync(ScmState.StartPending, deadline);
        if (status.State == ScmState.Stopped) return;
        if (status.State != ScmState.StopPending)
        {
            using var service = Open(ServiceStop) ?? throw NotInstalled();
            if (!ControlService(service, ServiceControlStop, out _) && Marshal.GetLastWin32Error() is var error && error != ErrorServiceNotActive)
                throw Failure(error);
        }
        await WaitWhileAsync(ScmState.StopPending, deadline);
    }

    private static async Task<ScmStatus> WaitWhileAsync(ScmState state, DateTime deadline)
    {
        while (true)
        {
            var status = Query() ?? throw NotInstalled();
            if (status.State != state) return status;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Service masih {status.State} setelah timeout.");
            await Task.Delay(250);
        }
    }

    private static ServiceHandle? Open(uint access)
    {
        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) throw Failure(Marshal.GetLastWin32Error());
        var service = OpenServiceW(manager, ServiceLayout.Name, access);
        if (!service.IsInvalid) return service;
        int error = Marshal.GetLastWin32Error();
        service.Dispose();
        return error == ErrorServiceDoesNotExist ? null : throw Failure(error);
    }

    private static InvalidOperationException NotInstalled() => new("Service FreeLLMAPI not installed.");

    private static Exception Failure(int error) => error == ErrorAccessDenied
        ? new UnauthorizedAccessException("Account ini tidak punya permission untuk control service FreeLLMAPI. Klik \"Update\" di section Service.")
        : new Win32Exception(error);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(ServiceHandle service, int argCount, IntPtr args);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(ServiceHandle service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);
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
    /// server/data/freeapi.db, or FREEAPI_DB_PATH from .env — which the server resolves
    /// against its working directory, the repo root both in the launcher and the service.
    /// </summary>
    public static string DatabasePath(string repo) =>
        ReadValue(repo, "FREEAPI_DB_PATH") is { Length: > 0 } custom
            ? Path.GetFullPath(custom, repo)
            : Path.Combine(repo, "server", "data", "freeapi.db");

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

/// <summary>A kill-on-close job: children placed in it die with this process, so none is orphaned.</summary>
internal static class ChildProcessJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    // Never closed on purpose: Windows closes it when this process exits, killing the children.
    private static readonly IntPtr Handle = Create();

    public static void Add(Process process)
    {
        if (Handle == IntPtr.Zero) return;
        try { AssignProcessToJobObject(Handle, process.Handle); }
        catch (InvalidOperationException) { /* Exited already. */ }
    }

    private static IntPtr Create()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
        };
        int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)length);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return job;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
