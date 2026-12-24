using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PocketHub.Pc;

/// <summary>Where Apollo keeps its files. The Windows app finds sunshine.conf; tests point at a temp folder.</summary>
public interface IApolloFiles
{
    /// <summary>Full path of Apollo's sunshine.conf, or null when Apollo isn't installed where we can see it.</summary>
    string? ConfigFile();
}

/// <summary>
/// One app in Apollo's app list. Id is the handheld's cache key: Apollo's app UUID upper-case, else
/// "name:" + the lower-cased name. Cover is the SHA-256 (hex) of the box art file, served at
/// /v1/library/covers/{cover}. Playnite is what the Playnite add-on says about it, null without the add-on.
/// </summary>
public sealed record LibraryGame(string Id, string Name, string? Uuid, string? PlayniteId, string? Cover, bool Desktop, PlayniteInfo? Playnite = null);

/// <summary>Why the library is empty, when it is. Null when apps.json was read.</summary>
public enum LibraryProblem { ApolloNotFound, AppsUnreadable }

public sealed record LibrarySnapshot(string Revision, IReadOnlyList<LibraryGame> Games, LibraryProblem? Problem)
{
    public static readonly LibrarySnapshot Empty = new(LibraryRevision.Of([], null), [], LibraryProblem.ApolloNotFound);
}

/// <summary>
/// The PC game library, read from Apollo's apps.json (which Playnite's Apollo sync fills). Re-reads the file
/// when it changes and raises <see cref="Changed"/> with the new snapshot. Box art is hashed once per file
/// version and served by hash.
/// </summary>
public sealed class AppLibrary : BackgroundService
{
    public const int MaxGames = 5000;
    public const int MaxNameLength = 200;
    public const long MaxCoverBytes = 3 * 1024 * 1024;
    public const long MaxAppsFileBytes = 16 * 1024 * 1024;
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    /// <summary>Box art files are looked at this often: Playnite's sync writes and replaces them without touching apps.json.</summary>
    public static readonly TimeSpan ArtCheckInterval = TimeSpan.FromSeconds(30);
    /// <summary>How long the last good list stays when apps.json (or Apollo's folder) is gone, as while Apollo updates.</summary>
    public static readonly TimeSpan MissingHold = TimeSpan.FromMinutes(2);

    private readonly IApolloFiles? _files;
    private readonly PlayniteStore? _playnite;
    private readonly TimeProvider _time;
    private readonly ILogger<AppLibrary> _log;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly Dictionary<FileVersion, string> _hashes = new();
    private volatile LibrarySnapshot _snapshot = LibrarySnapshot.Empty;
    private volatile Dictionary<string, string> _coverFiles = new(StringComparer.OrdinalIgnoreCase);
    private FileVersion? _loadedFrom;
    private bool _loaded;
    private int _playniteVersion;
    private List<AppEntry> _entries = [];
    /// <summary>The box art files the list was built from, one per entry; null where there was none to read.</summary>
    private List<FileVersion?> _art = [];
    private DateTimeOffset _artCheckedAt;
    /// <summary>Set when a cover's file turned out to be a different one: the next refresh looks at once.</summary>
    private volatile bool _artStale;
    private DateTimeOffset? _missingSince;

    public AppLibrary(IApolloFiles? files, TimeProvider time, ILogger<AppLibrary> log, PlayniteStore? playnite = null)
    {
        _files = files;
        _playnite = playnite;
        _time = time;
        _log = log;
    }

    public LibrarySnapshot Current => _snapshot;

    /// <summary>Raised after a refresh that changed the revision.</summary>
    public event Action<LibrarySnapshot>? Changed;

    /// <summary>Finds a game by its id or its Apollo UUID, ignoring case.</summary>
    public LibraryGame? Find(string idOrUuid) =>
        _snapshot.Games.FirstOrDefault(g =>
            string.Equals(g.Id, idOrUuid, StringComparison.OrdinalIgnoreCase)
            || (g.Uuid is not null && string.Equals(g.Uuid, idOrUuid, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Re-reads apps.json if it changed since the last read (a cheap file stat otherwise), adds what Playnite knows
    /// about each game, and returns the current snapshot. Safe to call from any thread.
    /// </summary>
    public async Task<LibrarySnapshot> RefreshAsync(CancellationToken cancellationToken)
    {
        await _refresh.WaitAsync(cancellationToken);
        try
        {
            var before = _snapshot.Revision;
            var next = Load();
            var playniteVersion = _playnite?.Version ?? 0;
            if (next is null && playniteVersion == _playniteVersion) return _snapshot;
            _playniteVersion = playniteVersion;
            if (next is not null) _coverFiles = next.Value.Covers;
            var snapshot = WithPlaynite(next?.Snapshot ?? _snapshot);
            _snapshot = snapshot;
            if (snapshot.Revision != before)
            {
                _log.LogInformation("Library has {Count} games (revision {Revision})", snapshot.Games.Count, snapshot.Revision);
                Changed?.Invoke(snapshot);
            }
            return snapshot;
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>Playnite's Apollo sync uses the Playnite id as the app's UUID too, so an app without a playnite:// link is found by that.</summary>
    private LibrarySnapshot WithPlaynite(LibrarySnapshot snapshot)
    {
        if (_playnite is null) return snapshot;
        var games = snapshot.Games.Select(g => g with { Playnite = _playnite.Info(g.PlayniteId ?? g.Uuid) }).ToList();
        return snapshot with { Games = games, Revision = LibraryRevision.Of(games, snapshot.Problem) };
    }

    /// <summary>
    /// Reads the box art whose SHA-256 is <paramref name="sha256"/>. Returns null when no game has it, or when the
    /// file changed on disk since it was hashed (the next refresh then picks up the new hash).
    /// </summary>
    public async Task<CoverImage?> ReadCoverAsync(string sha256, CancellationToken cancellationToken)
    {
        if (!_coverFiles.TryGetValue(sha256, out var path)) return null;
        byte[] bytes;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxCoverBytes)
            {
                _artStale = true;
                return null;
            }
            bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase))
        {
            _artStale = true;
            return null;
        }
        var type = ImageType(bytes);
        return type is null ? null : new CoverImage(bytes, type);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, _time);
        do
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogError(e, "Library refresh failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private (LibrarySnapshot Snapshot, Dictionary<string, string> Covers)? Load()
    {
        string? configFile;
        try
        {
            configFile = _files?.ConfigFile();
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not find Apollo's config");
            configFile = null;
        }
        var configDir = configFile is null ? null : Path.GetDirectoryName(configFile);
        if (configDir is null || !Directory.Exists(configDir)) return Missing(LibraryProblem.ApolloNotFound);

        var appsFile = AppsFile(configFile!, configDir);
        var version = FileVersion.Of(appsFile);
        if (version is null) return Missing(LibraryProblem.AppsUnreadable);
        _missingSince = null;
        var assetsDir = Path.Combine(Path.GetDirectoryName(configDir) ?? configDir, "assets");
        if (_loaded && Equals(_loadedFrom, version))
            return ArtChanged(configDir, assetsDir) ? Build(version, configDir, assetsDir) : null;

        try
        {
            if (version.Length > MaxAppsFileBytes) throw new InvalidDataException("apps.json is too large");
            _entries = ParseApps(File.ReadAllText(appsFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Playnite's sync may be writing the file right now. Keep what we have and try again on the next poll.
            _log.LogWarning("Could not read {File}: {Message}", appsFile, e.Message);
            if (_loaded && _snapshot.Problem is null) return null;
            return Publish(null, [], LibraryProblem.AppsUnreadable);
        }
        return Build(version, configDir, assetsDir);
    }

    /// <summary>
    /// Apollo's list can't be found. An update of Apollo or a sync that swaps the file takes it away for a moment, and an
    /// empty list would clear the handheld's copy, so the last good one stays for <see cref="MissingHold"/>.
    /// </summary>
    private (LibrarySnapshot, Dictionary<string, string>)? Missing(LibraryProblem problem)
    {
        var now = _time.GetUtcNow();
        _missingSince ??= now;
        if (_loadedFrom is not null && now - _missingSince < MissingHold) return null;
        return Publish(null, [], problem);
    }

    /// <summary>True when a box art file appeared, went or was replaced since the list was built. Checked now and then.</summary>
    private bool ArtChanged(string configDir, string assetsDir)
    {
        var now = _time.GetUtcNow();
        if (!_artStale && now - _artCheckedAt < ArtCheckInterval) return false;
        _artStale = false;
        _artCheckedAt = now;
        return !_entries.Select(e => ArtFile(e, configDir, assetsDir)).SequenceEqual(_art);
    }

    private static FileVersion? ArtFile(AppEntry entry, string configDir, string assetsDir) =>
        ResolveImage(entry.ImagePath, configDir, assetsDir) is { } path ? FileVersion.Of(path) : null;

    /// <summary>The library from the entries last read, with the box art as it is on disk now.</summary>
    private (LibrarySnapshot, Dictionary<string, string>) Build(FileVersion version, string configDir, string assetsDir)
    {
        var covers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<FileVersion>();
        var games = new List<LibraryGame>(_entries.Count);
        var art = new List<FileVersion?>(_entries.Count);
        foreach (var entry in _entries)
        {
            var file = ArtFile(entry, configDir, assetsDir);
            var cover = file is null ? null : CoverHash(ref file, seen);
            if (cover is not null) covers[cover] = file!.Path;
            art.Add(file);
            games.Add(new LibraryGame(entry.Id, entry.Name, entry.Uuid, entry.PlayniteId, cover, entry.Desktop));
        }
        _art = art;
        _artCheckedAt = _time.GetUtcNow();
        // Forget hashes of files no game uses any more.
        foreach (var stale in _hashes.Keys.Where(k => !seen.Contains(k)).ToList()) _hashes.Remove(stale);
        return Publish(version, games, null, covers);
    }

    private (LibrarySnapshot, Dictionary<string, string>) Publish(
        FileVersion? from, List<LibraryGame> games, LibraryProblem? problem, Dictionary<string, string>? covers = null)
    {
        _loaded = true;
        _loadedFrom = from;
        return (new LibrarySnapshot(LibraryRevision.Of(games, problem), games, problem),
            covers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The image's hash, or null when it isn't one. A file that can't be read right now becomes null, so it is tried again.</summary>
    private string? CoverHash(ref FileVersion? file, HashSet<FileVersion> seen)
    {
        if (file is null || file.Length == 0 || file.Length > MaxCoverBytes) return null;
        seen.Add(file);
        if (_hashes.TryGetValue(file, out var known)) return known;
        try
        {
            var bytes = File.ReadAllBytes(file.Path);
            if (ImageType(bytes) is null) return null;
            return _hashes[file] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            file = null;
            return null;
        }
    }

    /// <summary>apps.json lives where sunshine.conf's file_apps says (relative to the config folder), by default config\apps.json.</summary>
    internal static string AppsFile(string configFile, string configDir)
    {
        string? configured = null;
        try
        {
            if (File.Exists(configFile)) ApolloHooks.Read(File.ReadAllText(configFile)).TryGetValue("file_apps", out configured);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Fall back to the default name.
        }
        configured = configured?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(configured)) configured = "apps.json";
        return Path.IsPathRooted(configured) ? configured : Path.Combine(configDir, configured);
    }

    /// <summary>
    /// Apollo's image-path: absolute, or relative to its assets folder. Apollo's own placeholder (box.png) counts as no
    /// cover, so the handheld draws its own.
    /// </summary>
    internal static string? ResolveImage(string? imagePath, string configDir, string assetsDir)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        var value = imagePath.Trim().Trim('"');
        if (!Path.IsPathRooted(value) && string.Equals(Path.GetFileName(value), "box.png", StringComparison.OrdinalIgnoreCase))
            return null;
        var candidates = Path.IsPathRooted(value)
            ? new[] { value }
            : new[] { Path.Combine(assetsDir, value), Path.Combine(configDir, value) };
        return candidates.FirstOrDefault(File.Exists);
    }

    internal sealed record AppEntry(string Id, string Name, string? Uuid, string? PlayniteId, string? ImagePath, bool Desktop);

    private static readonly Regex PlayniteLink = new(
        @"playnite://(?:play|playnite/start)/\{?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.CultureInvariant);

    /// <summary>Parses apps.json. Entries without a name are skipped, later duplicates of an id are dropped.</summary>
    internal static List<AppEntry> ParseApps(string json)
    {
        var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (root is not JsonObject obj || obj["apps"] is not JsonArray apps) throw new InvalidDataException("apps.json has no apps list");

        var result = new List<AppEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in apps)
        {
            if (result.Count >= MaxGames) break;
            if (node is not JsonObject app) continue;
            var name = Clean(Text(app["name"]), MaxNameLength);
            if (name is null) continue;
            var uuid = Clean(Text(app["uuid"]), 64)?.ToUpperInvariant();
            var id = uuid ?? "name:" + name.ToLowerInvariant();
            if (!ids.Add(id)) continue;

            var commands = new List<string>();
            if (Text(app["cmd"]) is { } cmd) commands.Add(cmd);
            if (app["detached"] is JsonArray detached) commands.AddRange(detached.Select(Text).OfType<string>());
            var playnite = commands.Select(c => PlayniteLink.Match(c)).FirstOrDefault(m => m.Success)?.Groups[1].Value.ToLowerInvariant();
            var desktop = commands.All(string.IsNullOrWhiteSpace) && string.Equals(name, "Desktop", StringComparison.OrdinalIgnoreCase);

            result.Add(new AppEntry(id, name, uuid, playnite, Text(app["image-path"]), desktop));
        }
        return result;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) return null;
        return cleaned.Length > max ? cleaned[..max] : cleaned;
    }

    /// <summary>The image's content type from its first bytes: PNG, JPEG or WebP, else null.</summary>
    internal static string? ImageType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return "image/jpeg";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    private sealed record FileVersion(string Path, long Length, DateTime WrittenUtc)
    {
        public static FileVersion? Of(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new FileVersion(info.FullName, info.Length, info.LastWriteTimeUtc) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }
}

public sealed record CoverImage(byte[] Bytes, string ContentType);

/// <summary>A short, stable fingerprint of the library's content. Equal libraries get the same revision.</summary>
public static class LibraryRevision
{
    public static string Of(IReadOnlyList<LibraryGame> games, LibraryProblem? problem)
    {
        var text = new StringBuilder();
        text.Append(problem?.ToString() ?? "ok").Append('\n');
        foreach (var g in games)
        {
            text.Append(g.Id).Append('\t').Append(g.Name).Append('\t').Append(g.PlayniteId).Append('\t')
                .Append(g.Cover).Append('\t').Append(g.Desktop ? '1' : '0');
            if (g.Playnite is { } p)
                text.Append('\t').Append(p.Installed ? '1' : '0').Append(p.Installing ? '1' : '0').Append('\t').Append(p.PlaytimeSec)
                    .Append('\t').Append(p.PlayCount).Append('\t').Append(p.LastPlayed?.ToUnixTimeSeconds())
                    .Append('\t').AppendJoin('|', p.Genres).Append('\t').Append(p.Source);
            text.Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16].ToLowerInvariant();
    }
}
