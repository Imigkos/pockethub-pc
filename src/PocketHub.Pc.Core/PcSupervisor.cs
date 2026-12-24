using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PocketHub.Pc;

/// <summary>Why the PC went to sleep, for the tray notification and the log.</summary>
public enum SleepReason { Handheld, UpSnap, Idle, Tray }

/// <summary>Where idle sleep was called off: the PC app's own window or tray, or a paired handheld.</summary>
public enum IdleSleepCanceller { Pc, Handheld }

/// <summary>
/// Owns the app's live state and the once-every-few-seconds checks: Apollo health and idle sleep.
/// Also carries out sleep requests, after a short delay so the HTTP answer reaches the caller first.
/// </summary>
public sealed class PcSupervisor : BackgroundService
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ShortestSleep = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SleepDelay = TimeSpan.FromSeconds(2);

    private readonly SettingsStore _settings;
    private readonly IApolloProbe _probe;
    private readonly IApolloService _apollo;
    private readonly IPowerControl _power;
    private readonly IUserActivity _activity;
    private readonly TimeProvider _time;
    private readonly ILogger<PcSupervisor> _log;
    private readonly object _gate = new();
    private ITimer? _pendingSleep;
    private SleepReason? _pendingReason;
    private bool _warned;
    private readonly DownloadMonitor? _downloads;
    /// <summary>When the PC woke, while nobody has used or streamed from it since. Null otherwise.</summary>
    private DateTimeOffset? _unusedSince;
    private TimeSpan? _totalSleep;
    private DateTimeOffset _wakeCheckedAt;

    public PcSupervisor(
        SettingsStore settings,
        StreamTracker stream,
        ApolloWatchdog watchdog,
        IApolloProbe probe,
        IApolloService apollo,
        IPowerControl power,
        IUserActivity activity,
        TimeProvider time,
        ILogger<PcSupervisor> log,
        DownloadMonitor? downloads = null)
    {
        _downloads = downloads;
        _settings = settings;
        Stream = stream;
        Watchdog = watchdog;
        _probe = probe;
        _apollo = apollo;
        _power = power;
        _activity = activity;
        _time = time;
        _log = log;
        StartedAt = _wakeCheckedAt = time.GetUtcNow();
        _totalSleep = power.TotalSleep;
        IdleSleep = new IdleSleepState(IdleSleepDecision.None, null);
    }

    public StreamTracker Stream { get; }
    public ApolloWatchdog Watchdog { get; }
    public DateTimeOffset StartedAt { get; }
    public IdleSleepState IdleSleep { get; private set; }

    public bool SleepPending
    {
        get { lock (_gate) return _pendingSleep is not null; }
    }

    /// <summary>Raised once, about a minute before idle sleep, with the time it will happen.</summary>
    public event Action<DateTimeOffset>? IdleSleepWarning;

    /// <summary>Raised just before the PC is put to sleep.</summary>
    public event Action<SleepReason>? Sleeping;

    /// <summary>Raised when Windows refused to sleep, with who asked. An idle PC tries again after the idle time.</summary>
    public event Action<SleepReason>? SleepFailed;

    /// <summary>Raised when Apollo was started or restarted by the watchdog.</summary>
    public event Action<WatchdogAction>? ApolloRecovered;

    /// <summary>Asks for sleep in <see cref="SleepDelay"/>. Repeated requests while one is pending do nothing.</summary>
    public void RequestSleep(SleepReason reason)
    {
        lock (_gate)
        {
            if (_pendingSleep is not null) return;
            _log.LogInformation("Sleep requested by {Reason}", reason);
            _pendingReason = reason;
            _pendingSleep = _time.CreateTimer(_ => SleepNow(reason), null, SleepDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Raised when idle sleep was called off, with who called it off.</summary>
    public event Action<IdleSleepCanceller>? IdleSleepCancelled;

    /// <summary>
    /// Cancels the idle sleep that follows the last stream or an unused wake, including one in its last two seconds. The next stream
    /// arms it again. Returns false when no idle sleep was coming. Sleep asked for by a person is never cancelled here.
    /// </summary>
    public bool CancelIdleSleep(IdleSleepCanceller by = IdleSleepCanceller.Pc)
    {
        var armed = IdleSleep.SleepAt is not null || Stream.Snapshot.LastEndedAt is not null || _unusedSince is not null;
        lock (_gate)
        {
            if (_pendingReason == SleepReason.Idle)
            {
                _pendingSleep?.Dispose();
                _pendingSleep = null;
                _pendingReason = null;
                armed = true;
            }
        }
        Stream.ClearLastEnded();
        _unusedSince = null;
        IdleSleep = new IdleSleepState(IdleSleepDecision.None, null);
        _warned = false;
        if (!armed) return false;
        _log.LogInformation("Idle sleep cancelled from the {By}", by);
        IdleSleepCancelled?.Invoke(by);
        return true;
    }

    /// <summary>Call when Windows reports it resumed from sleep.</summary>
    public void NoteResume()
    {
        // Windows may only report a network wake once someone touches the PC, so the sleep clock decides when it can.
        if (_power.TotalSleep is null) Resumed();
        else CheckWake();
    }

    /// <summary>Notices that the PC slept since the last check, however it woke.</summary>
    private void CheckWake()
    {
        TimeSpan slept;
        DateTimeOffset wokeAt;
        lock (_gate)
        {
            if (_power.TotalSleep is not { } total) return;
            var now = _time.GetUtcNow();
            slept = total - (_totalSleep ?? total);
            // The earliest moment it can have woken: input after it means someone is at the PC.
            var awake = now - _wakeCheckedAt - slept;
            wokeAt = now - (awake > TimeSpan.Zero ? awake : TimeSpan.Zero);
            _totalSleep = total;
            _wakeCheckedAt = now;
            if (slept < ShortestSleep) return;
            _unusedSince = wokeAt;
        }
        _log.LogInformation("The PC woke after {Minutes:0.#} minutes asleep", slept.TotalMinutes);
        Resumed();
    }

    private void Resumed()
    {
        lock (_gate)
        {
            _pendingSleep?.Dispose();
            _pendingSleep = null;
            _pendingReason = null;
        }
        Stream.ClearLastEnded();
        Watchdog.NoteResume();
    }

    private void SleepNow(SleepReason reason)
    {
        lock (_gate)
        {
            // Cancelled in the last moment: the timer callback may already be running.
            if (_pendingSleep is null) return;
            _pendingSleep.Dispose();
            _pendingSleep = null;
            _pendingReason = null;
        }
        // A stream that ended before this sleep must not trigger idle sleep again after wake.
        Stream.ClearLastEnded();
        _unusedSince = null;
        Sleeping?.Invoke(reason);
        try
        {
            _power.Sleep();
        }
        catch (Exception e)
        {
            _log.LogError(e, "Windows refused to sleep");
            // Nobody is there to ask again.
            if (reason == SleepReason.Idle) _unusedSince = _time.GetUtcNow();
            SleepFailed?.Invoke(reason);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval, _time);
        do
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                _log.LogError(e, "Supervisor check failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One round of checks. Public so tests can drive it without waiting for the timer.</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Current;
        CheckWake();
        if (Stream.CatchUp()) _log.LogWarning("Apollo closed or restarted without ending its stream; the stream counts as ended");
        _downloads?.Check();
        await CheckApolloAsync(settings, cancellationToken);
        CheckIdleSleep(settings);
    }

    private async Task CheckApolloAsync(PcSettings settings, CancellationToken cancellationToken)
    {
        if (SleepPending) return;
        var info = await _probe.ReadAsync(cancellationToken);
        var service = SafeServiceState();
        var action = Watchdog.Observe(settings.Apollo.WatchdogEnabled, service, info);
        if (action == WatchdogAction.None) return;

        _log.LogWarning("Apollo not answering (service {State}); {Action}", service, action);
        try
        {
            if (action == WatchdogAction.StartService) _apollo.Start();
            else _apollo.Restart();
            ApolloRecovered?.Invoke(action);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Could not {Action} Apollo", action);
        }
    }

    private ServiceState SafeServiceState()
    {
        try
        {
            return _apollo.State;
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Could not read Apollo's service state");
            return ServiceState.Other;
        }
    }

    private void CheckIdleSleep(PcSettings settings)
    {
        var stream = Stream.Snapshot;
        var now = _time.GetUtcNow();
        var idle = _activity.IdleTime;
        if (_unusedSince is { } woke && (stream.Active || stream.LastEndedAt is not null || now - idle > woke)) _unusedSince = null;
        var state = IdleSleepPolicy.Evaluate(settings.AutoSleep, stream, idle, now, _unusedSince, _downloads?.LastSeen);
        IdleSleep = state;
        switch (state.Decision)
        {
            // Once per countdown. The time itself moves by a few milliseconds with every check, because Windows only
            // updates its input clock every 10 to 16 ms.
            case IdleSleepDecision.Warn when !_warned:
                _warned = true;
                IdleSleepWarning?.Invoke(state.SleepAt!.Value);
                break;
            case IdleSleepDecision.None:
                _warned = false;
                break;
            case IdleSleepDecision.Sleep:
                _warned = false;
                RequestSleep(SleepReason.Idle);
                break;
        }
    }
}
