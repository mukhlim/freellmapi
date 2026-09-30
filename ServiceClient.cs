using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace FreeLLMAPI.Launcher;

/// <summary>
/// Installs, updates and removes the Windows service by running the service host that ships
/// next to this exe, elevated (Service/Setup.cs). The launcher itself never runs elevated.
/// </summary>
internal static class ServiceSetup
{
    private const int ErrorCancelled = 1223;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string BundledExe => Path.Combine(AppContext.BaseDirectory, ServiceLayout.ExeName);

    public static string UserSid => WindowsIdentity.GetCurrent().User!.Value;

    /// <summary>Asks for elevation (UAC), waits, and returns what the setup reported.</summary>
    public static async Task<OpResult> RunElevatedAsync(string exe, params string[] args)
    {
        string resultFile = Path.Combine(Path.GetTempPath(), $"freellmapi-service-{Guid.NewGuid():N}.json");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        psi.ArgumentList.Add("--result");
        psi.ArgumentList.Add(resultFile);
        try
        {
            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Service setup tidak bisa di-run.");
            await process.WaitForExitAsync();
            return ReadResult(resultFile)
                ?? (process.ExitCode == 0 ? OpResult.Success : OpResult.Fail($"Service setup failed (exit code {process.ExitCode})."));
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ErrorCancelled)
        {
            return OpResult.Fail("Admin rights (UAC) ditolak, jadi service tidak diubah.");
        }
        finally
        {
            try { File.Delete(resultFile); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static OpResult? ReadResult(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var result = JsonSerializer.Deserialize<SetupResult>(File.ReadAllText(file), Json);
            if (result == null) return null;
            return result.Ok ? new OpResult(true, Message: result.Message) : OpResult.Fail(result.Message ?? "Service setup failed.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>SHA-256 of a file, or null when it is missing or unreadable.</summary>
    public static string? FileHash(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record SetupResult(bool Ok, string? Message);
}

/// <summary>
/// Follows the service's logs\server.log into the log panel: a service's output cannot be
/// piped to the launcher. Polls twice a second and opens the file each time with full
/// sharing, so the host can keep writing and rotating it.
/// </summary>
internal sealed class ServiceLogTail : IDisposable
{
    private const int Backlog = 64 * 1024;
    private const int MaxRead = 1024 * 1024;

    private readonly Action<DateTimeOffset, string> _write;
    private readonly System.Threading.Timer _timer;
    private readonly Lock _gate = new();
    private readonly MemoryStream _partial = new(); // A line not ended yet.
    private bool _enabled;
    private bool _followedBefore;
    private bool _skipFirstLine;
    private long _position;

    public ServiceLogTail(Action<DateTimeOffset, string> write)
    {
        _write = write;
        _timer = new System.Threading.Timer(_ => Poll(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// The first time, from the last 64 KB, so the server's recent output shows up in a
    /// launcher that just opened; after that from the end, so nothing shows twice.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (enabled == _enabled) return;
            _enabled = enabled;
            if (!enabled)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }
            long length = Length();
            _position = _followedBefore ? length : Math.Max(0, length - Backlog);
            _skipFirstLine = !_followedBefore && _position > 0; // The backlog starts mid-line.
            _followedBefore = true;
            _partial.SetLength(0);
            _timer.Change(0, 500);
        }
    }

    private void Poll()
    {
        if (!_gate.TryEnter()) return;
        try
        {
            if (!_enabled) return;
            using var stream = Open();
            if (stream == null)
            {
                // Missing (not written yet, or mid-rotation): read the next one from its start.
                _position = 0;
                _partial.SetLength(0);
                return;
            }
            long length = stream.Length;
            if (length < _position)
            {
                // Rotated: a new, shorter file.
                _position = 0;
                _partial.SetLength(0);
            }
            if (length == _position) return;
            stream.Position = _position;
            var buffer = new byte[Math.Min(length - _position, MaxRead)];
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            _position += read;
            Emit(buffer.AsSpan(0, read));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            _gate.Exit();
        }
    }

    private void Emit(ReadOnlySpan<byte> data)
    {
        while (true)
        {
            int newline = data.IndexOf((byte)'\n');
            if (newline < 0)
            {
                _partial.Write(data);
                return;
            }
            _partial.Write(data[..newline]);
            string line = Encoding.UTF8.GetString(_partial.GetBuffer(), 0, (int)_partial.Length).TrimEnd('\r');
            _partial.SetLength(0);
            data = data[(newline + 1)..];
            if (_skipFirstLine)
            {
                _skipFirstLine = false;
                continue;
            }
            if (line.Length == 0) continue;
            var (time, text) = ServiceLogFormat.Parse(line);
            _write(time, text);
        }
    }

    private static FileStream? Open()
    {
        try
        {
            return new FileStream(ServiceLayout.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static long Length()
    {
        try
        {
            var info = new FileInfo(ServiceLayout.LogPath);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _enabled = false;
            _timer.Dispose();
        }
    }
}
