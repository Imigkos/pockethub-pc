namespace PocketHub.Pc;

/// <summary>What the app needs from Windows. The Windows project implements these; tests use fakes.</summary>
public interface IPowerControl
{
    /// <summary>Puts the PC to sleep (S3 or modern standby, whatever Windows offers).</summary>
    void Sleep();

    /// <summary>
    /// How long the PC has been asleep in total since Windows started. It only grows by sleeping, so a jump means the
    /// PC woke. Null when that can't be told.
    /// </summary>
    TimeSpan? TotalSleep => null;
}

/// <summary>One running Apollo process. The start time is null when Windows doesn't let this app read it.</summary>
public sealed record ApolloProcess(int Pid, DateTimeOffset? StartedAt)
{
    public bool IsSameAs(ApolloProcess other) =>
        Pid == other.Pid && (StartedAt is null || other.StartedAt is null || StartedAt == other.StartedAt);
}

public interface IApolloProcesses
{
    /// <summary>Every Apollo process running now; empty when Apollo isn't running.</summary>
    IReadOnlyList<ApolloProcess> Running();
}

public interface IUserActivity
{
    /// <summary>Time since the last keyboard, mouse or controller input in the user's session.</summary>
    TimeSpan IdleTime { get; }
}

public enum ServiceState { Missing, Stopped, Starting, Running, Stopping, Other }

public interface IApolloService
{
    ServiceState State { get; }
    void Start();
    void Restart();
}

public interface IApolloProbe
{
    /// <summary>Reads Apollo's /serverinfo on this PC. Returns null when it doesn't answer properly.</summary>
    Task<ServerInfo?> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>A process on this PC, identified by id and start time so a reused id is never mistaken for it.</summary>
public sealed record GameProcess(int Pid, string Name, DateTimeOffset StartedAt, string? Path);

/// <summary>Finds and ends the game's process. The Windows project reads the foreground window; tests use a fake.</summary>
public interface IGameProcesses
{
    /// <summary>The process that owns the foreground window in the user's session, or null.</summary>
    GameProcess? Foreground();

    /// <summary>How much of its monitor the foreground window covers, 0 to 1. Null when Windows can't say.</summary>
    double? ForegroundCoverage() => null;

    /// <summary>The process with this id, or null when there is none.</summary>
    GameProcess? Find(int pid);

    /// <summary>True while the same process (id and start time) still runs.</summary>
    bool IsAlive(GameProcess process);

    /// <summary>False when the process's window has stopped answering Windows ("Not responding").</summary>
    bool IsResponding(GameProcess process);

    /// <summary>Ends the process and its children. True when it is gone.</summary>
    bool Kill(GameProcess process);
}
