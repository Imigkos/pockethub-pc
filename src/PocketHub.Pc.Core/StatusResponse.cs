namespace PocketHub.Pc;

/// <summary>The answer to GET /v1/status. Schema 1; add fields, never rename them.</summary>
public sealed record StatusResponse(
    int Schema,
    string Service,
    string Version,
    string PcName,
    StatusPower Power,
    StatusApollo Apollo,
    StatusStream Stream,
    StatusAutoSleep AutoSleep,
    StatusLibrary Library)
{
    public static StatusResponse Build(PcSupervisor supervisor, IUserActivity activity, PcSettings settings, DateTimeOffset now, LibrarySnapshot? library = null)
    {
        library ??= LibrarySnapshot.Empty;
        var watchdog = supervisor.Watchdog.Status;
        var stream = supervisor.Stream.Snapshot;
        var idle = supervisor.IdleSleep;
        return new StatusResponse(
            1,
            "pockethub-pc",
            PcApi.Version,
            Environment.MachineName,
            new StatusPower(
                supervisor.SleepPending ? "sleeping" : "awake",
                (long)(now - supervisor.StartedAt).TotalSeconds,
                (long)activity.IdleTime.TotalSeconds),
            new StatusApollo(
                watchdog.ApolloReady,
                watchdog.Service,
                watchdog.ServerInfo?.AppVersion,
                watchdog.ServerInfo?.UniqueId,
                new StatusWatchdog(settings.Apollo.WatchdogEnabled, watchdog.Health, watchdog.LastActionAt, watchdog.ActionsLastHour)),
            new StatusStream(stream.Active, stream.Game, stream.Client, stream.Since),
            new StatusAutoSleep(settings.AutoSleep.Enabled, settings.AutoSleep.IdleMinutes, idle.SleepAt),
            new StatusLibrary(library.Revision, library.Games.Count, library.Problem));
    }
}

public sealed record StatusPower(string State, long AppUptimeSec, long UserIdleSec);

public sealed record StatusApollo(bool Ready, ServiceState Service, string? Version, string? HostId, StatusWatchdog Watchdog);

public sealed record StatusWatchdog(bool Enabled, WatchdogHealth Health, DateTimeOffset? LastRestartAt, int RestartsLastHour);

/// <summary>Active is true while a client watches. Game stays set while it is paused on the PC.</summary>
public sealed record StatusStream(bool Active, StreamGame? Game, string? Client, DateTimeOffset? Since);

public sealed record StatusAutoSleep(bool Enabled, int IdleMinutes, DateTimeOffset? SleepAt);

/// <summary>The library's revision, so a handheld that polls status knows when to fetch /v1/library again.</summary>
public sealed record StatusLibrary(string Revision, int Games, LibraryProblem? Problem);
