namespace PocketHub.Pc;

/// <summary>
/// Why Apollo can't stream right now, in words, for the window and the tray. The handheld words the same states the same
/// way (<c>PocketHubPcStatus.apolloProblem()</c> in pockethub-stream).
/// </summary>
/// <param name="Passing">It sorts itself out: nothing to do but wait.</param>
public sealed record ApolloProblem(string Headline, string Detail, bool Passing = false)
{
    public static ApolloProblem Of(WatchdogStatus status) => status switch
    {
        { Health: WatchdogHealth.Recovering } =>
            new("Apollo is restarting", "It stopped answering, so PocketHub is starting it again.", Passing: true),
        { Health: WatchdogHealth.GaveUp } =>
            new("Apollo keeps failing", $"PocketHub restarted it {ApolloWatchdog.MaxActionsPerHour} times this hour and stopped for now. Try restarting the PC."),
        { Health: WatchdogHealth.Missing } or { Service: ServiceState.Missing } =>
            new("Apollo isn't installed", "Install Apollo on this PC, then PocketHub picks it up on its own."),
        { Service: ServiceState.Starting } =>
            new("Apollo is starting", "It usually answers within a minute.", Passing: true),
        { Service: ServiceState.Stopping } =>
            new("Apollo is stopping", "Windows is closing its service.", Passing: true),
        { Health: WatchdogHealth.Disabled, Service: ServiceState.Stopped } =>
            new("Apollo is stopped", "Start ApolloService in Windows, or have PocketHub restart Apollo when it stops."),
        { Service: ServiceState.Stopped } =>
            new("Apollo is stopped", "PocketHub starts it again if it stays that way."),
        { Health: WatchdogHealth.Disabled } =>
            new("Apollo isn't answering", "Restart it, or have PocketHub do that when it stops answering."),
        _ => new("Apollo isn't answering yet", "PocketHub restarts it if it stays silent."),
    };
}
