using System.Text.Json;

namespace PocketHub.Pc;

/// <summary>The stream as last known, with the Apollo processes that ran it.</summary>
public sealed record SavedStream(StreamSnapshot Snapshot, IReadOnlyList<ApolloProcess> Apollo, DateTimeOffset LastEventAt);

/// <summary>An Apollo event the app didn't take, kept by the hook command until the app reads it.</summary>
public sealed record MissedEvent(ApolloEvent Event, StreamGame? Game, string? Client, DateTimeOffset At, IReadOnlyList<ApolloProcess> Apollo);

/// <summary>
/// Keeps the stream across restarts and updates of this app: its last state, and the events Apollo's hook command
/// couldn't deliver meanwhile. A file that can't be read or written only means that memory is lost, never an error.
/// </summary>
public sealed class StreamStateFile
{
    private const long MaxMissedBytes = 64 * 1024;
    private readonly string _state;
    private readonly string _missed;

    public StreamStateFile(string folder)
    {
        _state = Path.Combine(folder, "stream-state.json");
        _missed = Path.Combine(folder, "missed-apollo-events.jsonl");
    }

    public SavedStream? Load() => Quietly(() =>
        File.Exists(_state) && JsonSerializer.Deserialize<SavedStream>(File.ReadAllText(_state)) is { Snapshot: not null, Apollo: not null } saved
            ? saved : null);

    public void Save(SavedStream stream) => Quietly<object>(() =>
    {
        var part = _state + ".part";
        File.WriteAllText(part, JsonSerializer.Serialize(stream));
        File.Move(part, _state, overwrite: true);
        return null;
    });

    public void AddMissed(MissedEvent ev) => Quietly<object>(() =>
    {
        // Only the latest events matter; don't grow while the app stays closed for weeks.
        if (File.Exists(_missed) && new FileInfo(_missed).Length > MaxMissedBytes) File.Delete(_missed);
        File.AppendAllText(_missed, JsonSerializer.Serialize(ev) + "\n");
        return null;
    });

    /// <summary>The missed events, oldest first. Each is returned once.</summary>
    public IReadOnlyList<MissedEvent> TakeMissed() => Quietly(() =>
    {
        if (!File.Exists(_missed)) return null;
        var reading = _missed + ".reading";
        File.Move(_missed, reading, overwrite: true);
        var events = File.ReadLines(reading)
            .Select(line => Quietly(() => JsonSerializer.Deserialize<MissedEvent>(line)))
            // Without its Apollo there would be no way to notice that the stream is over.
            .OfType<MissedEvent>().Where(e => e.Apollo is { Count: > 0 }).OrderBy(e => e.At).ToList();
        File.Delete(reading);
        return events;
    }) ?? [];

    private static T? Quietly<T>(Func<T?> work) where T : class
    {
        try
        {
            return work();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
