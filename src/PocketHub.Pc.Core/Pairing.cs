using System.Security.Cryptography;

namespace PocketHub.Pc;

/// <summary>
/// Pairs a handheld with this PC. The tray shows a 6-digit code for a few minutes; the handheld sends it
/// to POST /v1/pair and receives a long random token, of which only the SHA-256 hash is stored.
/// </summary>
public sealed class Pairing
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    public const int MaxAttempts = 5;

    private readonly SettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private string? _code;
    private DateTimeOffset _expiresAt;
    private int _attempts;
    private PairingWindow _closedBecause = PairingWindow.Closed;

    public Pairing(SettingsStore settings, TimeProvider time)
    {
        _settings = settings;
        _time = time;
    }

    /// <summary>Raised after a handheld pairs, so the tray can close its pairing window.</summary>
    public event Action<PairedDevice>? Paired;

    /// <summary>Starts a pairing window and returns the code to show. Replaces any earlier code.</summary>
    public string StartCode()
    {
        lock (_gate)
        {
            _code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _expiresAt = _time.GetUtcNow() + CodeLifetime;
            _attempts = 0;
            return _code;
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _code = null;
            _closedBecause = PairingWindow.Closed;
        }
    }

    public bool IsOpen => Window == PairingWindow.Open;

    /// <summary>Whether the code that was shown last still works, and if not, why.</summary>
    public PairingWindow Window
    {
        get
        {
            lock (_gate)
            {
                if (_code is null) return _closedBecause;
                return _time.GetUtcNow() < _expiresAt ? PairingWindow.Open : PairingWindow.Expired;
            }
        }
    }

    public PairResult TryPair(string? code, string? deviceName)
    {
        string token;
        PairedDevice device;
        lock (_gate)
        {
            if (_code is null || _time.GetUtcNow() >= _expiresAt)
            {
                if (_code is not null) _closedBecause = PairingWindow.Expired;
                _code = null;
                return PairResult.NotOpen;
            }
            if (code is null || !Secrets.FixedTimeEquals(code.Trim(), _code))
            {
                if (++_attempts >= MaxAttempts)
                {
                    _code = null;
                    _closedBecause = PairingWindow.TooManyWrongCodes;
                }
                return PairResult.WrongCode;
            }
            _code = null;
            _closedBecause = PairingWindow.Closed;

            token = Secrets.NewToken();
            device = new PairedDevice
            {
                Id = Secrets.NewToken(8),
                Name = CleanName(deviceName),
                TokenSha256 = Secrets.Sha256Hex(token),
                PairedAt = _time.GetUtcNow(),
            };
        }

        _settings.Update(s => s with { Devices = [.. s.Devices, device] });
        Paired?.Invoke(device);
        return PairResult.Success(device, token);
    }

    /// <summary>Finds the paired device that owns a bearer token, or null.</summary>
    public PairedDevice? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Secrets.Sha256Hex(token);
        PairedDevice? match = null;
        foreach (var device in _settings.Current.Devices)
            if (Secrets.FixedTimeEquals(device.TokenSha256, hash)) match = device;
        return match;
    }

    /// <summary>Raised when a handheld unpairs itself, so the tray can say so.</summary>
    public event Action<PairedDevice>? Unpaired;

    public void Revoke(string deviceId) =>
        _settings.Update(s => s with { Devices = s.Devices.Where(d => d.Id != deviceId).ToList() });

    /// <summary>The handheld asked to be forgotten (DELETE /v1/pair).</summary>
    public void Unpair(PairedDevice device)
    {
        Revoke(device.Id);
        Unpaired?.Invoke(device);
    }

    private static string CleanName(string? name)
    {
        var cleaned = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "Handheld";
        return cleaned.Length > 60 ? cleaned[..60] : cleaned;
    }
}

public sealed record PairResult(PairOutcome Outcome, PairedDevice? Device = null, string? Token = null)
{
    public static readonly PairResult NotOpen = new(PairOutcome.NotOpen);
    public static readonly PairResult WrongCode = new(PairOutcome.WrongCode);
    public static PairResult Success(PairedDevice device, string token) => new(PairOutcome.Paired, device, token);
}

public enum PairOutcome { Paired, NotOpen, WrongCode }

public enum PairingWindow
{
    /// <summary>No code is shown, or it was used.</summary>
    Closed,
    Open,
    Expired,
    TooManyWrongCodes,
}
