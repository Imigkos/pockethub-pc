namespace PocketHub.Pc;

public enum WatchdogAction { None, StartService, RestartService }

public enum WatchdogHealth
{
    /// <summary>Apollo answers.</summary>
    Ok,
    /// <summary>Apollo doesn't answer yet; still inside a grace period or below the failure threshold.</summary>
    Waiting,
    /// <summary>The watchdog started or restarted Apollo and is waiting for it to come back.</summary>
    Recovering,
    /// <summary>Too many restarts in the last hour; the watchdog waits for Apollo to recover by itself.</summary>
    GaveUp,
    /// <summary>The Apollo service isn't installed.</summary>
    Missing,
    Disabled,
}

public sealed record WatchdogStatus(
    WatchdogHealth Health,
    bool ApolloReady,
    ServerInfo? ServerInfo,
    ServiceState Service,
    DateTimeOffset? LastActionAt,
    int ActionsLastHour);

/// <summary>
/// Restarts Apollo when it stops answering /serverinfo, and starts it when its service is stopped.
/// Waits after app start, after wake from sleep and after each restart, and makes at most
/// <see cref="MaxActionsPerHour"/> attempts an hour so a broken install doesn't restart forever.
/// </summary>
public sealed class ApolloWatchdog
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);
    public const int FailuresBeforeRestart = 3;
    public const int MaxActionsPerHour = 3;

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly List<DateTimeOffset> _actions = [];
    private DateTimeOffset _graceUntil;
    private int _failures;
    private WatchdogStatus _status;

    public ApolloWatchdog(TimeProvider time)
    {
        _time = time;
        _graceUntil = time.GetUtcNow() + Grace;
        _status = new WatchdogStatus(WatchdogHealth.Waiting, false, null, ServiceState.Other, null, 0);
    }

    public WatchdogStatus Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>Call after the PC wakes: Apollo needs a moment before it answers again.</summary>
    public void NoteResume()
    {
        lock (_gate)
        {
            _graceUntil = _time.GetUtcNow() + Grace;
            _failures = 0;
        }
    }

    /// <summary>Feeds one observation and returns what to do about it.</summary>
    public WatchdogAction Observe(bool enabled, ServiceState service, ServerInfo? serverInfo)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            _actions.RemoveAll(t => now - t >= TimeSpan.FromHours(1));
            var lastAction = _actions.Count > 0 ? _actions[^1] : (DateTimeOffset?)null;

            WatchdogHealth health;
            var action = WatchdogAction.None;

            if (serverInfo is not null)
            {
                _failures = 0;
                health = WatchdogHealth.Ok;
            }
            else if (service == ServiceState.Missing)
            {
                health = WatchdogHealth.Missing;
            }
            else if (!enabled)
            {
                health = WatchdogHealth.Disabled;
            }
            else
            {
                _failures++;
                var inGrace = now < _graceUntil;
                var wantsAction = service == ServiceState.Stopped
                    ? WatchdogAction.StartService
                    : _failures >= FailuresBeforeRestart && service is ServiceState.Running or ServiceState.Other
                        ? WatchdogAction.RestartService
                        : WatchdogAction.None;

                if (inGrace)
                {
                    health = lastAction is not null && now - lastAction < Grace ? WatchdogHealth.Recovering : WatchdogHealth.Waiting;
                }
                else if (wantsAction == WatchdogAction.None)
                {
                    health = WatchdogHealth.Waiting;
                }
                else if (_actions.Count >= MaxActionsPerHour)
                {
                    health = WatchdogHealth.GaveUp;
                }
                else
                {
                    action = wantsAction;
                    _actions.Add(now);
                    lastAction = now;
                    _graceUntil = now + Grace;
                    _failures = 0;
                    health = WatchdogHealth.Recovering;
                }
            }

            _status = new WatchdogStatus(health, serverInfo is not null, serverInfo, service, lastAction, _actions.Count);
            return action;
        }
    }
}
