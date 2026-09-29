using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// Owns the node server process and the maintenance commands (git/npm). Every child is
/// placed in a kill-on-close job object, so nothing is orphaned if the launcher dies.
/// </summary>
internal sealed class ServerController
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private Process? _server;
    private bool _stopRequested;

    /// <summary>A line of output. Raised on a background thread.</summary>
    public event Action<string>? Output;

    /// <summary>The server exited on its own (not via <see cref="StopAsync"/>). Raised on a background thread.</summary>
    public event Action<int>? UnexpectedExit;

    public bool IsRunning => _server is { HasExited: false };

    public void Start(string repo, string nodePath, int port, string host, bool production)
    {
        if (IsRunning) return;

        var psi = CreateStartInfo(nodePath, repo, nodePath);
        psi.ArgumentList.Add(Path.Combine("server", "dist", "index.js"));
        // dotenv never overrides variables that are already set, so these win over .env.
        psi.Environment["PORT"] = port.ToString();
        psi.Environment["HOST"] = host;
        if (production) psi.Environment["NODE_ENV"] = "production";

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) Output?.Invoke(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) Output?.Invoke(e.Data); };
        process.Exited += (_, _) => OnServerExited(process);

        _stopRequested = false;
        process.Start();
        ChildProcessJob.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _server = process;
    }

    public async Task StopAsync()
    {
        var process = _server;
        if (process == null) return;
        _stopRequested = true;
        try
        {
            if (!process.HasExited)
            {
                // The server has no shutdown hook; SQLite (WAL) is safe to terminate.
                process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(timeout.Token);
            }
        }
        catch (InvalidOperationException) { /* Already gone. */ }
        catch (OperationCanceledException) { /* Gave up waiting. */ }
        finally
        {
            if (ReferenceEquals(_server, process)) _server = null;
            process.Dispose();
        }
    }

    private void OnServerExited(Process process)
    {
        if (!ReferenceEquals(_server, process)) return;
        _server = null;
        if (_stopRequested) return;

        int code;
        try { code = process.ExitCode; } catch (InvalidOperationException) { code = -1; }
        UnexpectedExit?.Invoke(code);
    }

    /// <summary>
    /// Runs a shell command line (e.g. "npm ci") in the repo and streams its output.
    /// Stdout lines are also collected into <paramref name="capture"/> when given.
    /// </summary>
    public async Task<int> RunCommandAsync(string repo, string? nodePath, string commandLine, List<string>? capture = null)
    {
        var psi = CreateStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), repo, nodePath);
        psi.Arguments = $"/d /s /c \"{commandLine}\"";

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (capture != null) lock (capture) capture.Add(e.Data);
            Output?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) Output?.Invoke(e.Data); };
        process.Start();
        ChildProcessJob.Add(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    public static async Task<bool> PingAsync(int port)
    {
        try
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{port}/api/ping");
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, string workingDir, string? nodePath)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Plain output for the log view: no colours, spinners or progress bars.
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["FORCE_COLOR"] = "0";
        psi.Environment["npm_config_color"] = "false";
        psi.Environment["npm_config_progress"] = "false";
        psi.Environment["npm_config_fund"] = "false";
        psi.Environment["npm_config_audit"] = "false";

        // Make a configured node.exe (and its npm) win over whatever is on PATH.
        if (!string.IsNullOrEmpty(nodePath) && Path.GetDirectoryName(nodePath) is { } nodeDir)
            psi.Environment["PATH"] = nodeDir + Path.PathSeparator + psi.Environment["PATH"];
        return psi;
    }
}

internal static class ChildProcessJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    // Never closed on purpose: Windows closes it when the launcher exits, killing the children.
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
