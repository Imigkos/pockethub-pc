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
    private readonly IApolloProcesses? _processes;
    private readonly StreamStateFile? _file;
    private StreamSnapshot _snapshot = new(false, null, null, null, null);
    /// <summary>Apollo's processes at the last event. Once they are all gone, so is whatever they streamed.</summary>
    private IReadOnlyList<ApolloProcess> _apollo = [];
    private DateTimeOffset _lastEventAt;

    /// <summary>
    /// The client name Apollo gives a launch from its web API, which PocketHub PC uses to start a game before the
    /// handheld's stream opens. Nobody watches such a start yet, so it counts as paused until a client connects.
    /// </summary>
    public const string WebLaunchClient = "ApolloDisplay";

    /// <param name="processes">Tells whether the Apollo that reported the stream still runs. Null: never checked.</param>
    /// <param name="file">Keeps the stream across a restart of this app. Null: kept in memory only.</param>
    public StreamTracker(TimeProvider time, IApolloProcesses? processes = null, StreamStateFile? file = null)
    {
        _time = time;
        _processes = processes;
        _file = file;
        if (file?.Load() is not { } saved) return;
        // An ended stream starts its idle countdown again, so a PC app that just started never sleeps the PC at once.
        _snapshot = saved.Snapshot with { LastEndedAt = saved.Snapshot.LastEndedAt is null ? null : time.GetUtcNow() };
        _apollo = saved.Apollo;
        _lastEventAt = saved.LastEventAt;
    }

    public StreamSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public event Action<StreamSnapshot>? Changed;

    public void Apply(ApolloEvent ev, StreamGame? game, string? client) =>
        Apply(ev, game, client, _time.GetUtcNow(), RunningApollo() ?? []);

    private void Apply(ApolloEvent ev, StreamGame? game, string? client, DateTimeOffset at, IReadOnlyList<ApolloProcess> apollo)
    {
        var now = _time.GetUtcNow();
        StreamSnapshot next;
        lock (_gate)
        {
            // A missed event that is read late must not undo a newer one.
            if (at < _lastEventAt) return;
            _lastEventAt = at;
            _apollo = apollo;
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
            Save();
        }
        Changed?.Invoke(next);
    }

    /// <summary>
    /// Brings the stream in line with what really runs: applies events Apollo sent while this app wasn't answering, then
    /// ends the stream if the Apollo that ran it is gone (it crashed or was restarted, so it never said "stop").
    /// Returns true when Apollo was gone.
    /// </summary>
    public bool CatchUp()
    {
        foreach (var missed in _file?.TakeMissed() ?? [])
            Apply(missed.Event, missed.Game, missed.Client, missed.At, missed.Apollo);

        IReadOnlyList<ApolloProcess> before;
        lock (_gate)
        {
            if ((!_snapshot.Active && _snapshot.Game is null) || _apollo.Count == 0) return false;
            before = _apollo;
        }
        if (RunningApollo() is not { } running || before.Any(b => running.Any(b.IsSameAs))) return false;

        StreamSnapshot next;
        lock (_gate)
        {
            if (!ReferenceEquals(before, _apollo)) return false; // A new Apollo reported a stream meanwhile.
            next = _snapshot = new StreamSnapshot(false, null, null, null, _time.GetUtcNow());
            _apollo = [];
            Save();
        }
        Changed?.Invoke(next);
        return true;
    }

    /// <summary>Null when Windows couldn't say; that is never taken as "gone".</summary>
    private IReadOnlyList<ApolloProcess>? RunningApollo()
    {
        try
        {
            return _processes?.Running();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private void Save() => _file?.Save(new SavedStream(_snapshot, _apollo, _lastEventAt));

    /// <summary>
    /// Forgets that a stream ended, so idle sleep fires at most once per stream. Called after the PC
    /// slept or when the user cancels the pending sleep.
    /// </summary>
    public void ClearLastEnded()
    {
        lock (_gate)
        {
            if (_snapshot.LastEndedAt is null) return;
            _snapshot = _snapshot with { LastEndedAt = null };
            Save();
        }
    }

    private static bool SameGame(StreamGame a, StreamGame b) =>
        a.Uuid is not null && b.Uuid is not null
            ? string.Equals(a.Uuid, b.Uuid, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a.Name, b.Name, StringComparison.Ordinal);

    public static bool TryParseEvent(string? value, out ApolloEvent ev) =>
        Enum.TryParse(value, ignoreCase: true, out ev) && Enum.IsDefined(ev);
}
