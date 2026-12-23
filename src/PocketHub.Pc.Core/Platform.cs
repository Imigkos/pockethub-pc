namespace PocketHub.Pc;

/// <summary>What the app needs from Windows. The Windows project implements these; tests use fakes.</summary>
public interface IPowerControl
{
    /// <summary>Puts the PC to sleep (S3 or modern standby, whatever Windows offers).</summary>
    void Sleep();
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

    /// <summary>The process with this id, or null when there is none.</summary>
    GameProcess? Find(int pid);

    /// <summary>True while the same process (id and start time) still runs.</summary>
    bool IsAlive(GameProcess process);

    /// <summary>False when the process's window has stopped answering Windows ("Not responding").</summary>
    bool IsResponding(GameProcess process);

    /// <summary>Ends the process and its children. True when it is gone.</summary>
    bool Kill(GameProcess process);
}
