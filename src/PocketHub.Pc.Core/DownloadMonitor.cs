using System.Net.NetworkInformation;

namespace PocketHub.Pc;

/// <summary>
/// Notices a download from how fast data arrives at this PC, whichever program or store fetches it. Idle sleep waits
/// for it. Short bursts (a mail check, a web page) don't count.
/// </summary>
public sealed class DownloadMonitor
{
    /// <summary>Data arriving at least this fast, in two checks in a row, is a download: 4 Mbps.</summary>
    public const long BytesPerSecond = 500_000;
    private static readonly TimeSpan ShortestSample = TimeSpan.FromSeconds(5);
    /// <summary>A longer gap means the PC slept or stalled; its average says nothing.</summary>
    private static readonly TimeSpan LongestSample = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyDictionary<string, long>> _received;
    private IReadOnlyDictionary<string, long>? _last;
    private DateTimeOffset _lastAt;
    private bool _wasBusy;

    /// <param name="received">Bytes received so far, per network adapter.</param>
    public DownloadMonitor(TimeProvider time, Func<IReadOnlyDictionary<string, long>> received)
    {
        _time = time;
        _received = received;
    }

    /// <summary>When a download was last seen running, or null.</summary>
    public DateTimeOffset? LastSeen { get; private set; }

    public void Check()
    {
        var now = _time.GetUtcNow();
        var elapsed = now - _lastAt;
        if (_last is not null && elapsed >= TimeSpan.Zero && elapsed < ShortestSample) return;
        IReadOnlyDictionary<string, long> current;
        try
        {
            current = _received();
        }
        catch (NetworkInformationException)
        {
            return;
        }
        // The busiest adapter, not the sum: a VPN or virtual switch counts the same data again.
        var most = _last is null ? 0 : current.Max(c => _last.TryGetValue(c.Key, out var before) ? (long?)(c.Value - before) : null) ?? 0;
        var busy = _last is not null && elapsed > TimeSpan.Zero && elapsed <= LongestSample && most / elapsed.TotalSeconds >= BytesPerSecond;
        if (busy && _wasBusy) LastSeen = now;
        _wasBusy = busy;
        _last = current;
        _lastAt = now;
    }

    /// <summary>This PC's own counters.</summary>
    public static IReadOnlyDictionary<string, long> SystemReceived() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First().GetIPStatistics().BytesReceived);
}
