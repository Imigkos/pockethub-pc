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
    DateTimeOffset? LastEndedAt)
{
    /// <summary>When Apollo started <see cref="Game"/>; kept while it is paused and resumed. Null without a game.</summary>
    public DateTimeOffset? GameSince { get; init; }
}

/// <summary>Knows whether a stream is running, which game it shows, and when the last one ended.</summary>
public sealed class StreamTracker
{
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private StreamSnapshot _snapshot = new(false, null, null, null, null);

    /// <summary>
    /// The client name Apollo gives a launch from its web API, which PocketHub PC uses to start a game before the
    /// handheld's stream opens. Nobody watches such a start yet, so it counts as paused until a client connects.
    /// </summary>
    public const string WebLaunchClient = "ApolloDisplay";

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
            var headless = ev == ApolloEvent.Start && string.Equals(client, WebLaunchClient, StringComparison.Ordinal);
            var sameGame = current.Game is not null && (game is null || SameGame(current.Game, game));
            next = ev switch
            {
                ApolloEvent.Start when headless => new StreamSnapshot(false, game ?? current.Game, null, null, now)
                {
                    GameSince = sameGame ? current.GameSince ?? now : now,
                },
                ApolloEvent.Start or ApolloEvent.Resume => new StreamSnapshot(
                    true,
                    game ?? current.Game,
                    client ?? current.Client,
                    current.Active ? current.Since : now,
                    current.LastEndedAt)
                {
                    GameSince = sameGame || ev == ApolloEvent.Resume ? current.GameSince ?? now : now,
                },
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

    private static bool SameGame(StreamGame a, StreamGame b) =>
        a.Uuid is not null && b.Uuid is not null
            ? string.Equals(a.Uuid, b.Uuid, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a.Name, b.Name, StringComparison.Ordinal);

    public static bool TryParseEvent(string? value, out ApolloEvent ev) =>
        Enum.TryParse(value, ignoreCase: true, out ev) && Enum.IsDefined(ev);
}
