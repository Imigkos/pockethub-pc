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
