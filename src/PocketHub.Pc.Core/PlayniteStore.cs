using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PocketHub.Pc;

/// <summary>What Playnite knows about a game of the library, as /v1/library serves it. Playtime is in seconds.</summary>
public sealed record PlayniteInfo(
    bool Installed, bool Installing, long PlaytimeSec, long PlayCount, DateTimeOffset? LastPlayed, IReadOnlyList<string> Genres, string? Source);

/// <summary>A game Playnite reports as running. Process is the one Playnite saw start, when it is known and was found.</summary>
public sealed record PlayniteGame(string Id, string Name, DateTimeOffset StartedAt, string? InstallDirectory, GameProcess? Process);

/// <summary>
/// The last things the Playnite add-on told PocketHub: which games run, start or install, and each game's playtime,
/// genres and installed state. The library is kept on disk, so it still shows while Playnite is closed. Thread safe.
/// </summary>
public sealed class PlayniteStore
{
    public const int MaxGames = 50_000;
    public const int MaxGenres = 12;
    public const int MaxActive = 50;
    public const long MaxLibraryBytes = 32 * 1024 * 1024;
    /// <summary>The add-on reports every 30 seconds; after this long without a word, Playnite is gone.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromSeconds(95);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string? _file;
    private readonly TimeProvider _time;
    private readonly ILogger<PlayniteStore> _log;
    private readonly IGameProcesses? _processes;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _stopped = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, PlayniteLibraryGame> _library = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _installing = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _launching = new(StringComparer.OrdinalIgnoreCase);
    private List<PlayniteGame> _running = [];
    private string? _stamp;
    private string? _addonVersion;
    private DateTimeOffset? _lastReport;
    private int _version;

    /// <param name="file">Where the library is kept between runs; null keeps it in memory only.</param>
    public PlayniteStore(string? file, TimeProvider time, ILogger<PlayniteStore> log, IGameProcesses? processes = null)
    {
        _file = file;
        _time = time;
        _log = log;
        _processes = processes;
        if (file is null || !File.Exists(file)) return;
        try
        {
            if (JsonSerializer.Deserialize<PlayniteLibrary>(File.ReadAllText(file), Json) is { } saved) Take(saved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Playnite sends it again the next time it runs.
            _log.LogWarning("Could not read {File}: {Message}", file, e.Message);
        }
    }

    /// <summary>True while the add-on keeps reporting, so while Playnite is open.</summary>
    public bool Connected
    {
        get { lock (_gate) return IsConnected(); }
    }

    public string? AddonVersion
    {
        get { lock (_gate) return _addonVersion; }
    }

    public int Games
    {
        get { lock (_gate) return _library.Count; }
    }

    /// <summary>Goes up whenever <see cref="Info"/> may answer differently.</summary>
    public int Version
    {
        get { lock (_gate) { ForgetOldInstalls(); return _version; } }
    }

    /// <summary>Playnite ids of the games being installed right now.</summary>
    public IReadOnlyCollection<string> Installing
    {
        get { lock (_gate) return IsConnected() ? _installing.ToArray() : []; }
    }

    /// <summary>
    /// The games Playnite says are running. Playnite may close itself once a game has started: a game then counts as
    /// running for as long as its process does.
    /// </summary>
    public IReadOnlyList<PlayniteGame> Running
    {
        get
        {
            List<PlayniteGame> running;
            lock (_gate)
            {
                if (IsConnected() || _running.Count == 0) return _running;
                running = _running;
            }
            return running.Where(g => g.Process is { } p && IsAlive(p)).ToList();
        }
    }

    public PlayniteGame? RunningGame(string? playniteId) =>
        playniteId is null ? null : Running.FirstOrDefault(g => string.Equals(g.Id, playniteId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// When Playnite last saw this game stop, or null when it runs, is starting, or never stopped while PocketHub
    /// watched. Only known while Playnite is open.
    /// </summary>
    public DateTimeOffset? StoppedAt(string playniteId)
    {
        if (RunningGame(playniteId) is not null) return null;
        lock (_gate)
        {
            if (!IsConnected() || _launching.Contains(playniteId)) return null;
            return _stopped.TryGetValue(playniteId, out var at) ? at : null;
        }
    }

    /// <summary>What Playnite knows about one of its games, or null when it doesn't have it.</summary>
    public PlayniteInfo? Info(string? playniteId)
    {
        if (playniteId is null) return null;
        lock (_gate)
        {
            if (!_library.TryGetValue(playniteId, out var game)) return null;
            return new PlayniteInfo(game.Installed, !game.Installed && IsConnected() && _installing.Contains(playniteId),
                game.Playtime, game.PlayCount, Date(game.LastPlayed), game.Genres!, game.Source);
        }
    }

    /// <summary>Takes a report from the add-on. True when PocketHub doesn't hold the add-on's current library yet.</summary>
    public bool Apply(PlayniteActivity report)
    {
        var now = _time.GetUtcNow();
        List<PlayniteGame> before;
        lock (_gate) before = _running;

        var running = new List<PlayniteGame>();
        foreach (var item in (report.Running ?? []).Take(MaxActive))
        {
            if (Id(item.Id) is not { } id || running.Any(g => g.Id == id)) continue;
            var known = before.FirstOrDefault(g => g.Id == id);
            var started = Date(item.StartedAt) ?? known?.StartedAt ?? now;
            // Looked up once, when it is new, so a process id Windows reuses later is never mistaken for the game.
            var process = known is { Process: not null } && known.StartedAt == started ? known.Process : Find(item.ProcessId);
            running.Add(new PlayniteGame(id, Clean(item.Name, AppLibrary.MaxNameLength) ?? "A game", started, Clean(item.InstallDirectory, 1000), process));
        }

        lock (_gate)
        {
            foreach (var gone in _running.Where(g => running.All(r => r.Id != g.Id)))
            {
                // Closing Playnite doesn't close the game.
                if (report.Closing) running.Add(gone);
                else
                {
                    _stopped[gone.Id] = now;
                    _log.LogInformation("Playnite: {Name} stopped", gone.Name);
                }
            }
            foreach (var added in running.Where(r => _running.All(g => g.Id != r.Id)))
                _log.LogInformation("Playnite: {Name} started (process {Pid})", added.Name, added.Process?.Pid);
            _running = running;
            _launching = Ids(report.Launching);
            var installing = Ids(report.Installing);
            if (!installing.SetEquals(_installing))
            {
                _installing = installing;
                _version++;
            }
            if (!IsConnected() && !report.Closing) _log.LogInformation("Playnite is open (add-on {Version})", report.AddonVersion);
            _addonVersion = Clean(report.AddonVersion, 40);
            _lastReport = report.Closing ? null : now;
            if (report.Closing)
            {
                _log.LogInformation("Playnite closed");
                ForgetOldInstalls();
            }
            return !report.Closing && report.LibraryStamp is { Length: > 0 } stamp && stamp != _stamp;
        }
    }

    /// <summary>Takes the add-on's whole library and saves it.</summary>
    public void Apply(PlayniteLibrary library)
    {
        PlayniteLibrary clean;
        lock (_gate) clean = Take(library);
        _log.LogInformation("Playnite: library with {Count} games", clean.Games!.Count);
        if (_file is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(clean, Json));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Could not save {File}: {Message}", _file, e.Message);
        }
    }

    private PlayniteLibrary Take(PlayniteLibrary library)
    {
        var games = new Dictionary<string, PlayniteLibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in (library.Games ?? []).Take(MaxGames))
        {
            if (Id(game?.Id) is not { } id) continue;
            games[id] = new PlayniteLibraryGame
            {
                Id = id,
                Installed = game!.Installed,
                Playtime = Math.Max(0, game.Playtime),
                PlayCount = Math.Max(0, game.PlayCount),
                LastPlayed = Date(game.LastPlayed)?.ToString("O", CultureInfo.InvariantCulture),
                Genres = (game.Genres ?? []).Select(g => Clean(g, 60)).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Take(MaxGenres).ToList(),
                Source = Clean(game.Source, 60),
            };
        }
        _library = games;
        _stamp = Clean(library.Stamp, 100);
        _version++;
        return new PlayniteLibrary { Stamp = _stamp, Games = games.Values.ToList() };
    }

    private bool IsConnected() => _lastReport is { } at && _time.GetUtcNow() - at < SilentAfter;

    private void ForgetOldInstalls()
    {
        if (_installing.Count == 0 || IsConnected()) return;
        _installing = new(StringComparer.OrdinalIgnoreCase);
        _version++;
    }

    private GameProcess? Find(int pid)
    {
        if (pid <= 4) return null;
        try
        {
            return _processes?.Find(pid);
        }
        catch (Exception e)
        {
            _log.LogDebug(e, "Could not look up process {Pid}", pid);
            return null;
        }
    }

    private bool IsAlive(GameProcess process)
    {
        try
        {
            return _processes?.IsAlive(process) ?? false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static HashSet<string> Ids(List<string>? ids) =>
        new((ids ?? []).Take(MaxActive).Select(Id).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    private static string? Id(string? value) => Guid.TryParse(value, out var id) ? id.ToString("D") : null;

    private static DateTimeOffset? Date(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }
}
