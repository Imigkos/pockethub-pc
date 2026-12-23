using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PocketHub.Pc.Windows;

/// <summary>
/// The app without a window or tray icon, started by the boot task so the handheld can reach the PC while it waits at
/// the Windows sign-in screen. It answers status, library and sleep and keeps Apollo running. It quits when the tray
/// app, which starts at sign-in, asks for its place.
/// </summary>
internal static class BeforeSignIn
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SleptWhenLongerThan = TimeSpan.FromMinutes(1);

    public static int Run(FileLog log)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Write("error", "app", e.ExceptionObject.ToString() ?? "");
        if (HandOver.IsListening(SettingsStore.Peek(AppPaths.Settings).Port))
        {
            log.Info("Not starting before sign-in: PocketHub PC already runs");
            return 0;
        }
        try
        {
            log.Info($"Started {PcApi.Version} before sign-in, elevated={WindowsSetup.IsElevated}");
            RunAsync(log).GetAwaiter().GetResult();
            log.Info("The tray app takes over");
            return 0;
        }
        catch (Exception e)
        {
            log.Write("error", "host", e.ToString());
            return 1;
        }
    }

    private static async Task RunAsync(FileLog log)
    {
        var settings = new SettingsStore(AppPaths.Settings);
        var apollo = new WindowsApolloService(() => settings.Current.Apollo.ServiceName);
        using var http = new HttpClient();
        var handOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // No Apollo web login: Windows can't decrypt the saved password until the user signs in.
        var platform = new PcPlatform(
            new HttpApolloProbe(http, () => settings.Current.Apollo.ServerInfoUrl),
            apollo,
            new WindowsPower(),
            new UnknownActivity(),
            TimeProvider.System,
            apollo,
            ApolloProcesses: new WindowsApolloProcesses(),
            StreamState: new StreamStateFile(AppPaths.Folder),
            ReceivedBytes: DownloadMonitor.SystemReceived,
            Tailscale: TailscaleProgram.Create(),
            HandOver: () => handOver.TrySetResult());
        await using var host = PcApi.Build(settings, new Pairing(settings, TimeProvider.System), platform, IPAddress.IPv6Any,
            logging: l => l.AddProvider(new FileLoggerProvider(log)));
        await host.StartAsync();
        var supervisor = host.Services.GetRequiredService<PcSupervisor>();
        supervisor.Sleeping += reason => log.Info($"Sleeping before sign-in, asked by {reason}");

        // Windows sends no power messages to a program without a desktop, so a gap in the clock means the PC slept.
        var last = DateTimeOffset.UtcNow;
        while (await Task.WhenAny(handOver.Task, Task.Delay(CheckInterval)) != handOver.Task)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - last > SleptWhenLongerThan)
            {
                log.Info("Resumed from sleep before sign-in");
                supervisor.NoteResume();
            }
            last = now;
        }
        await host.StopAsync();
    }

    /// <summary>
    /// Windows doesn't say here when someone last typed at the sign-in screen, so it counts as in use and idle sleep
    /// waits for the tray app.
    /// </summary>
    private sealed class UnknownActivity : IUserActivity
    {
        public TimeSpan IdleTime => TimeSpan.Zero;
    }
}
