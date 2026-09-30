using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FreeLLMAPI.Launcher;

internal sealed record LogEntry(DateTimeOffset Time, string Message);

internal sealed record OperationDto(string Name, string State, string? Message);

/// <summary>
/// Fans events out to every open /api/events stream. Log lines are kept so a panel that
/// (re)loads sees recent output. Thread-safe: the server's output arrives on pool threads.
/// </summary>
internal sealed class EventHub
{
    private const int Backlog = 3000;
    private readonly Lock _gate = new();
    private readonly Queue<LogEntry> _backlog = new();
    private readonly List<Channel<SseItem<object>>> _subscribers = [];
    private bool _closed;

    /// <summary><paramref name="time"/>: when it was written, for lines read back from a log file.</summary>
    public void Log(string message, DateTimeOffset? time = null)
    {
        var entry = new LogEntry(time ?? DateTimeOffset.Now, message);
        lock (_gate)
        {
            _backlog.Enqueue(entry);
            if (_backlog.Count > Backlog) _backlog.Dequeue();
            Broadcast(new SseItem<object>(entry, "log"));
        }
    }

    public void Publish(string type, object data)
    {
        lock (_gate) Broadcast(new SseItem<object>(data, type));
    }

    /// <summary>Clears the log for every panel, and for panels loaded later.</summary>
    public void ClearLog()
    {
        lock (_gate)
        {
            _backlog.Clear();
            Broadcast(new SseItem<object>(new { }, "log-clear"));
        }
    }

    public async IAsyncEnumerable<SseItem<object>> Subscribe(Func<IEnumerable<SseItem<object>>> initial, [EnumeratorCancellation] CancellationToken token)
    {
        // A stalled reader loses its oldest events instead of growing memory without bound;
        // roomy enough for an `npm ci` burst.
        var channel = Channel.CreateBounded<SseItem<object>>(new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_gate)
        {
            foreach (var item in initial()) channel.Writer.TryWrite(item);
            foreach (var entry in _backlog) channel.Writer.TryWrite(new SseItem<object>(entry, "log"));
            if (_closed) channel.Writer.TryComplete(); else _subscribers.Add(channel);
        }
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(token)) yield return item;
        }
        finally
        {
            lock (_gate) _subscribers.Remove(channel);
        }
    }

    /// <summary>Ends open streams so shutdown does not wait for them.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var subscriber in _subscribers) subscriber.Writer.TryComplete();
            _subscribers.Clear();
        }
    }

    private void Broadcast(SseItem<object> item)
    {
        foreach (var subscriber in _subscribers) subscriber.Writer.TryWrite(item);
    }
}
