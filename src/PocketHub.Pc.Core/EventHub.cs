using System.Threading.Channels;

namespace PocketHub.Pc;

/// <summary>One server-sent event: its name and the object sent as JSON data.</summary>
public sealed record PcEvent(string Name, object Data);

/// <summary>What the "library" event carries: enough for the handheld to decide whether to fetch /v1/library.</summary>
public sealed record LibraryEvent(string Revision, int Games);

/// <summary>
/// Fans PC events out to the handhelds listening on GET /v1/events: "stream" when Apollo starts, pauses,
/// resumes or stops a game or Playnite sees it end, or the game appears on screen, "library" when Apollo's app list or Playnite's facts change. A listener that falls behind loses its
/// oldest events rather than holding up the others.
/// </summary>
public sealed class EventHub
{
    public const int MaxListeners = 8;
    private const int Backlog = 32;

    private readonly object _gate = new();
    private readonly List<Channel<PcEvent>> _listeners = new();

    public EventHub(StreamTracker stream, AppLibrary library, GameControl games)
    {
        stream.Changed += s => Publish(new PcEvent("stream", StatusStream.Of(s, games)));
        games.GameEndedChanged += () => Publish(new PcEvent("stream", StatusStream.Of(stream.Snapshot, games)));
        games.GameShown += () => Publish(new PcEvent("stream", StatusStream.Of(stream.Snapshot, games)));
        library.Changed += l => Publish(new PcEvent("library", new LibraryEvent(l.Revision, l.Games.Count)));
    }

    public int Listeners
    {
        get { lock (_gate) return _listeners.Count; }
    }

    /// <summary>Starts listening. Returns null when <see cref="MaxListeners"/> are already connected.</summary>
    public Listener? Subscribe()
    {
        var channel = Channel.CreateBounded<PcEvent>(new BoundedChannelOptions(Backlog)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_gate)
        {
            if (_listeners.Count >= MaxListeners) return null;
            _listeners.Add(channel);
        }
        return new Listener(channel.Reader, () =>
        {
            lock (_gate) _listeners.Remove(channel);
            channel.Writer.TryComplete();
        });
    }

    public void Publish(PcEvent ev)
    {
        lock (_gate)
            foreach (var listener in _listeners) listener.Writer.TryWrite(ev);
    }

    public sealed class Listener(ChannelReader<PcEvent> reader, Action stop) : IDisposable
    {
        private int _disposed;
        public ChannelReader<PcEvent> Reader { get; } = reader;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) stop();
        }
    }
}
