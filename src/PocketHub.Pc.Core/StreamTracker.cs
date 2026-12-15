namespace PocketHub.Pc;

/// <summary>Apollo events, as sent by the hook command Apollo runs around every streamed app.</summary>
public enum ApolloEvent
{
    /// <summary>global_prep_cmd "do": an app was launched for a client.</summary>
    Start,
    /// <summary>global_state_cmd "do": a client came back to a paused app.</summary>
    Resume,
    /// <summary>global_state_cmd "undo": the last client disconnected, the app keeps running.</summary>
    Pause,
    /// <summary>global_prep_cmd "undo": the app was quit.</summary>
    Stop,
}

public sealed record StreamGame(string? Uuid, string Name);

public sealed record StreamSnapshot(
    bool Active,
    StreamGame? Game,
    string? Client,
    DateTimeOffset? Since,
    DateTimeOffset? LastEndedAt);

/// <summary>Knows whether a stream is running, which game it shows, and when the last one ended.</summary>
public sealed class StreamTracker
{
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private StreamSnapshot _snapshot = new(false, null, null, null, null);

    public StreamTracker(TimeProvider time) => _time = time;

    public StreamSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public event Action<StreamSnapshot>? Changed;

    public void Apply(ApolloEvent ev, StreamGame? game, string? client)
    {
        var now = _time.GetUtcNow();
        StreamSnapshot next;
        lock (_gate)
        {
            var current = _snapshot;
            next = ev switch
            {
                ApolloEvent.Start or ApolloEvent.Resume => new StreamSnapshot(
                    true,
                    game ?? current.Game,
                    client ?? current.Client,
                    current.Active ? current.Since : now,
                    current.LastEndedAt),
                // Paused: the game may still run on the PC, but nobody is watching it any more.
                ApolloEvent.Pause => current with { Active = false, Since = null, LastEndedAt = now },
                ApolloEvent.Stop => new StreamSnapshot(false, null, null, null, now),
                _ => current,
            };
            _snapshot = next;
        }
        Changed?.Invoke(next);
    }

    /// <summary>
    /// Forgets that a stream ended, so idle sleep fires at most once per stream. Called after the PC
    /// slept or when the user cancels the pending sleep.
    /// </summary>
    public void ClearLastEnded()
    {
        lock (_gate) _snapshot = _snapshot with { LastEndedAt = null };
    }

    public static bool TryParseEvent(string? value, out ApolloEvent ev) =>
        Enum.TryParse(value, ignoreCase: true, out ev) && Enum.IsDefined(ev);
}
