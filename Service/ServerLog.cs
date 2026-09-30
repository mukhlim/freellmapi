using System.Text;
using FreeLLMAPI.Launcher;

namespace FreeLLMAPI.Service;

/// <summary>
/// logs\server.log: the node server's output and the host's own notes, which the launcher
/// follows into its log panel (ServiceLogTail). Rotates by size, keeping a few generations.
/// Never throws: a full disk or a viewer holding the file must not take the server down.
/// </summary>
internal static class ServerLog
{
    private const long MaxBytes = 10 * 1024 * 1024;
    private const int Generations = 3;
    private static readonly Lock Gate = new();
    private static long _written = -1;

    public static void Write(string text)
    {
        lock (Gate)
        {
            try
            {
                string path = ServiceLayout.LogPath;
                Directory.CreateDirectory(ServiceLayout.LogsDir);
                if (_written < 0) _written = File.Exists(path) ? new FileInfo(path).Length : 0;
                if (_written > MaxBytes)
                {
                    Rotate(path);
                    _written = 0;
                }
                string line = ServiceLogFormat.Format(DateTimeOffset.Now, text) + Environment.NewLine;
                File.AppendAllText(path, line);
                _written += Encoding.UTF8.GetByteCount(line);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void Rotate(string path)
    {
        for (int generation = Generations - 1; generation >= 1; generation--)
            if (File.Exists($"{path}.{generation}")) File.Move($"{path}.{generation}", $"{path}.{generation + 1}", true);
        File.Move(path, path + ".1", true);
    }
}
