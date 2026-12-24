using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketHub.Pc;

/// <summary>Everything the app keeps between runs. Stored as JSON next to the user's app data.</summary>
public sealed record PcSettings
{
    public const int CurrentSchema = 1;

    public int Schema { get; init; } = CurrentSchema;

    /// <summary>Port of the PocketHub API the handheld talks to.</summary>
    public int Port { get; init; } = 47880;

    public SolCompatSettings SolCompat { get; init; } = new();
    public AutoSleepSettings AutoSleep { get; init; } = new();
    public ApolloSettings Apollo { get; init; } = new();
    public UpdateSettings Update { get; init; } = new();

    /// <summary>Handhelds paired with this PC. Only token hashes are kept.</summary>
    public IReadOnlyList<PairedDevice> Devices { get; init; } = [];

    /// <summary>Shared secret between the tray app and the Apollo hook command, both run by this user.</summary>
    public string HookSecret { get; init; } = "";

    /// <summary>Fills in secrets that are still empty, so a fresh install is usable without setup.</summary>
    public PcSettings WithGeneratedSecrets()
    {
        var result = this;
        if (string.IsNullOrEmpty(result.HookSecret))
            result = result with { HookSecret = Secrets.NewToken() };
        if (string.IsNullOrEmpty(result.SolCompat.Password))
            result = result with { SolCompat = result.SolCompat with { Password = Secrets.NewToken(16) } };
        return result;
    }
}

/// <summary>
/// Answers UpSnap's Sleep-On-LAN call (GET /sleep?format=JSON) so UpSnap's Sleep button works without sol.exe.
/// Off by default; when on it always requires HTTP Basic credentials.
/// </summary>
public sealed record SolCompatSettings
{
    public bool Enabled { get; init; }
    public int Port { get; init; } = 8009;
    public string User { get; init; } = "upsnap";
    public string Password { get; init; } = "";
}

public sealed record AutoSleepSettings
{
    public bool Enabled { get; init; } = true;

    /// <summary>Minutes after a stream ends, with nobody using the PC, before it sleeps.</summary>
    public int IdleMinutes { get; init; } = 20;
}

public sealed record ApolloSettings
{
    public string ServiceName { get; init; } = "ApolloService";
    public string ServerInfoUrl { get; init; } = "http://127.0.0.1:47989/serverinfo";
    public bool WatchdogEnabled { get; init; } = true;

    /// <summary>Apollo's web page on this PC. PocketHub signs in there to start and close games for the handheld.</summary>
    public string WebUrl { get; init; } = "https://127.0.0.1:47990";
    public string WebUser { get; init; } = "";

    /// <summary>Apollo's web password, encrypted for this Windows user (DPAPI). Empty when none is saved.</summary>
    public string WebPasswordProtected { get; init; } = "";

    public bool HasWebLogin => WebUser.Length > 0 && WebPasswordProtected.Length > 0;
}

public sealed record PairedDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string TokenSha256 { get; init; }
    public required DateTimeOffset PairedAt { get; init; }
}

public static class Secrets
{
    /// <summary>A random token written as lower-case hex.</summary>
    public static string NewToken(int bytes = 32) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
}

/// <summary>Loads and saves <see cref="PcSettings"/> atomically. Thread safe.</summary>
public sealed class SettingsStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private const string BackupSuffix = ".bak";

    private readonly string _path;
    private readonly object _gate = new();
    private PcSettings _current;

    public SettingsStore(string path)
    {
        _path = path;
        _current = Load(path).WithGeneratedSecrets();
        Save(_current);
    }

    public string Path => _path;

    public PcSettings Current
    {
        get { lock (_gate) return _current; }
    }

    public event Action<PcSettings>? Changed;

    public PcSettings Update(Func<PcSettings, PcSettings> change)
    {
        PcSettings next;
        lock (_gate)
        {
            next = change(_current);
            Save(next);
            _current = next;
        }
        Changed?.Invoke(next);
        return next;
    }

    /// <summary>The current settings as indented JSON, for a backup file.</summary>
    public string Export() => JsonSerializer.Serialize(Current, Json);

    /// <summary>Reads a backup made by <see cref="Export"/>. Throws <see cref="InvalidDataException"/> with a readable reason.</summary>
    public static PcSettings ParseBackup(string json)
    {
        PcSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<PcSettings>(json, Json);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("That file isn't a PocketHub PC settings backup.");
        }
        if (settings is null || !json.Contains("\"schema\"", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("That file isn't a PocketHub PC settings backup.");
        if (settings.Schema > PcSettings.CurrentSchema)
            throw new InvalidDataException("That backup comes from a newer PocketHub PC. Update this one first.");
        if (settings.Port is < 1 or > 65535 || settings.SolCompat.Port is < 1 or > 65535)
            throw new InvalidDataException("That backup has an impossible port number.");
        return settings with { Devices = settings.Devices ?? [] };
    }

    /// <summary>Replaces every setting with a backup's, filling in any secret the backup lacks.</summary>
    public PcSettings Restore(PcSettings backup) => Update(_ => backup.WithGeneratedSecrets());

    /// <summary>Reads settings without writing anything, for the short-lived hook command.</summary>
    public static PcSettings Peek(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<PcSettings>(File.ReadAllText(path), Json) ?? new PcSettings() : new PcSettings();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new PcSettings();
        }
    }

    private static PcSettings Load(string path)
    {
        if (!File.Exists(path)) return new PcSettings();
        try
        {
            return JsonSerializer.Deserialize<PcSettings>(File.ReadAllText(path), Json) ?? new PcSettings();
        }
        catch (JsonException)
        {
            // A crash or power cut can leave an empty or half file. Keep it for inspection and go on with the copy of the
            // last save, or start clean rather than refusing to run.
            File.Copy(path, path + ".broken", overwrite: true);
            return LoadBackup(path + BackupSuffix) ?? new PcSettings();
        }
    }

    private static PcSettings? LoadBackup(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<PcSettings>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Save(PcSettings settings)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.SerializeToUtf8Bytes(settings, Json);
        Write(_path, json);
        try
        {
            // Second, so at least one of the two is whole at any moment.
            Write(_path + BackupSuffix, json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The settings themselves are saved.
        }
    }

    /// <summary>Written in full, on the disk itself, before it takes the old file's place.</summary>
    private static void Write(string path, byte[] content)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}
