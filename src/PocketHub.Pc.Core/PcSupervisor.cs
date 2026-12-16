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
    private DateTimeOffset? _warnedFor;

    public PcSupervisor(
        SettingsStore settings,
        StreamTracker stream,
        ApolloWatchdog watchdog,
        IApolloProbe probe,
        IApolloService apollo,
        IPowerControl power,
        IUserActivity activity,
        TimeProvider time,
        ILogger<PcSupervisor> log)
    {
        _settings = settings;
        Stream = stream;
        Watchdog = watchdog;
        _probe = probe;
        _apollo = apollo;
        _power = power;
        _activity = activity;
        _time = time;
        _log = log;
        StartedAt = time.GetUtcNow();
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
    /// Cancels the idle sleep that follows the last stream, including one in its last two seconds. The next stream
    /// arms it again. Returns false when no idle sleep was coming. Sleep asked for by a person is never cancelled here.
    /// </summary>
    public bool CancelIdleSleep(IdleSleepCanceller by = IdleSleepCanceller.Pc)
    {
        var armed = IdleSleep.SleepAt is not null || Stream.Snapshot.LastEndedAt is not null;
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
        IdleSleep = new IdleSleepState(IdleSleepDecision.None, null);
        _warnedFor = null;
        if (!armed) return false;
        _log.LogInformation("Idle sleep cancelled from the {By}", by);
        IdleSleepCancelled?.Invoke(by);
        return true;
    }

    /// <summary>Call when Windows reports it resumed from sleep.</summary>
    public void NoteResume()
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
        Sleeping?.Invoke(reason);
        try
        {
            _power.Sleep();
        }
        catch (Exception e)
        {
            _log.LogError(e, "Windows refused to sleep");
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
        var state = IdleSleepPolicy.Evaluate(settings.AutoSleep, Stream.Snapshot, _activity.IdleTime, _time.GetUtcNow());
        IdleSleep = state;
        switch (state.Decision)
        {
            case IdleSleepDecision.Warn when state.SleepAt != _warnedFor:
                _warnedFor = state.SleepAt;
                IdleSleepWarning?.Invoke(state.SleepAt!.Value);
                break;
            case IdleSleepDecision.Sleep:
                _warnedFor = null;
                RequestSleep(SleepReason.Idle);
                break;
        }
    }
}
