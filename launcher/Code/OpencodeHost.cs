using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FreeLLMAPI.Launcher.Code;

internal enum AgentState { Stopped, Starting, Running, Failed }

/// <summary>
/// The launcher's own OpenCode v2 server (<c>opencode serve</c>) on a random loopback port, with a random password and the
/// generated config. It runs in a job object that kills it when the launcher goes, even on a crash, so no orphan keeps a port.
/// </summary>
internal sealed class OpencodeHost : IDisposable
{
    private readonly Action<string> _log;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private IntPtr _job;
    private bool _stopping;

    public OpencodeHost(Action<string> log) => _log = log;

    public event Action? Changed;

    public AgentState State { get; private set; } = AgentState.Stopped;
    public string? Error { get; private set; }
    public string? Version { get; private set; }
    public string? ExePath { get; private set; }
    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    private string _password = "";

    /// <summary>XDG_DATA_HOME of the server: OpenCode keeps its data in <c>opencode</c> under it.</summary>
    public static string DataHome => Path.Combine(CodeSettings.Dir, "opencode-data");

    /// <summary>OpenCode v2: the configured path, Bun's global install, or the first opencode on PATH.</summary>
    public static string? FindExe(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string bunGlobal = Path.Combine(home, ".bun", "install", "global", "node_modules", "@opencode", "cli", "bin", "opencode.exe");
        if (File.Exists(bunGlobal)) return bunGlobal;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string name in new[] { "opencode.exe", "opencode.cmd" })
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* A malformed PATH entry. */ }
            }
        }
        return null;
    }

    /// <summary>"2.4.2" from <c>opencode --version</c>, or null.</summary>
    public static async Task<string?> ReadVersionAsync(string exe)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process == null) return null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var match = System.Text.RegularExpressions.Regex.Match(output, @"(\d+\.\d+\.\d+)");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception ex) when (ex is Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task StartAsync(string configuredExe, IReadOnlyDictionary<string, string> environment)
    {
        await _gate.WaitAsync();
        try
        {
            if (State is AgentState.Running or AgentState.Starting) return;
            Set(AgentState.Starting, null);
            string? exe = FindExe(configuredExe);
            if (exe == null)
            {
                Set(AgentState.Failed, "OpenCode tidak ketemu. Install: bun add -g @opencode/cli (atau isi path-nya di Code → Settings).");
                return;
            }
            ExePath = exe;
            Version = await ReadVersionAsync(exe);
            if (Version == null || !System.Version.TryParse(Version, out var parsed) || parsed.Major < 2)
            {
                Set(AgentState.Failed, $"Butuh OpenCode v2 (ketemu: {Version ?? "versi tidak terbaca"} di {exe}).");
                return;
            }

            Port = FreePort();
            _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string arg in new[] { "serve", "--hostname", "127.0.0.1", "--port", Port.ToString() }) info.ArgumentList.Add(arg);
            info.Environment["OPENCODE_PASSWORD"] = _password;
            info.Environment.Remove("OPENCODE_SERVER_PASSWORD");
            info.Environment["OPENCODE_CONFIG"] = OpencodeConfig.FilePath;
            // Its own data folder (database, snapshots, repos, logs): in the shared ~/.local/share/opencode the sessions
            // and projects of every other OpenCode on this machine showed up here, and this pane's ones in theirs, where
            // either could delete them or switch them to a model the other cannot reach.
            Directory.CreateDirectory(DataHome);
            info.Environment["XDG_DATA_HOME"] = DataHome;
            foreach (var (name, value) in environment) info.Environment[name] = value;

            _stopping = false;
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _log(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _log(e.Data); };
            process.Exited += (_, _) => OnExited(process);
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                Set(AgentState.Failed, "OpenCode tidak bisa di-start: " + ex.Message);
                return;
            }
            AddToJob(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            _log($"OpenCode {Version} start di port {Port} (pid {process.Id}).");

            // Ready once the API answers.
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline && !process.HasExited)
            {
                try
                {
                    using var ping = Request(HttpMethod.Get, "/api/info");
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    using var reply = await _http.SendAsync(ping, cts.Token);
                    if (reply.IsSuccessStatusCode)
                    {
                        Set(AgentState.Running, null);
                        return;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { /* Not up yet. */ }
                await Task.Delay(400);
            }
            if (!process.HasExited)
            {
                _stopping = true;
                TryKill(process);
            }
            Set(AgentState.Failed, "OpenCode tidak menjawab dalam 45 detik. Cek tab Process di log.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var process = _process;
            _process = null;
            if (process == null)
            {
                if (State != AgentState.Failed) Set(AgentState.Stopped, null);
                return;
            }
            _stopping = true;
            TryKill(process);
            try { await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token); }
            catch (OperationCanceledException) { /* Left to the job object. */ }
            process.Dispose();
            Set(AgentState.Stopped, null);
            _log("OpenCode di-stop.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnExited(Process process)
    {
        if (_stopping || !ReferenceEquals(process, _process)) return;
        int code;
        try { code = process.ExitCode; }
        catch (InvalidOperationException) { code = -1; }
        _process = null;
        _log($"OpenCode berhenti sendiri (exit code {code}).");
        Set(AgentState.Failed, $"OpenCode berhenti (exit code {code}). Klik Start untuk menjalankannya lagi.");
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { /* Already gone. */ }
    }

    private void Set(AgentState state, string? error)
    {
        State = state;
        Error = error;
        if (error != null) _log(error);
        Changed?.Invoke();
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>A request to the OpenCode API, authenticated (Basic, user "opencode").</summary>
    public HttpRequestMessage Request(HttpMethod method, string pathAndQuery)
    {
        var request = new HttpRequestMessage(method, BaseUrl + pathAndQuery);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("opencode:" + _password)));
        return request;
    }

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

    // ───────────── Job object: the server dies with the launcher ─────────────

    private void AddToJob(Process process)
    {
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObject(IntPtr.Zero, null);
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose } };
                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, buffer, false);
                    SetInformationJobObject(_job, JobObjectExtendedLimitInformation, buffer, (uint)size);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            AssignProcessToJobObject(_job, process.Handle);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            _log("Job object tidak terpasang: " + ex.Message);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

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
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public void Dispose()
    {
        _stopping = true;
        if (_process != null) TryKill(_process);
        if (_job != IntPtr.Zero) CloseHandle(_job);
        _job = IntPtr.Zero;
        _http.Dispose();
    }
}
