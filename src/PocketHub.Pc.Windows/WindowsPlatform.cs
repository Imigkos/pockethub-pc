using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;

namespace PocketHub.Pc.Windows;

internal sealed class WindowsPower : IPowerControl
{
    public void Sleep() => Native.Sleep();
}

internal sealed class WindowsUserActivity : IUserActivity
{
    public TimeSpan IdleTime => Native.IdleTime();
}

/// <summary>Controls Apollo's Windows service. Starting and restarting need the elevated (Start with Windows) app.</summary>
internal sealed class WindowsApolloService : IApolloService
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);
    private readonly Func<string> _serviceName;

    public WindowsApolloService(Func<string> serviceName) => _serviceName = serviceName;

    public ServiceState State
    {
        get
        {
            using var service = new ServiceController(_serviceName());
            try
            {
                return service.Status switch
                {
                    ServiceControllerStatus.Running => ServiceState.Running,
                    ServiceControllerStatus.Stopped => ServiceState.Stopped,
                    ServiceControllerStatus.StartPending => ServiceState.Starting,
                    ServiceControllerStatus.StopPending => ServiceState.Stopping,
                    _ => ServiceState.Other,
                };
            }
            catch (InvalidOperationException)
            {
                return ServiceState.Missing;
            }
        }
    }

    public void Start()
    {
        using var service = new ServiceController(_serviceName());
        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
    }

    public void Restart()
    {
        using var service = new ServiceController(_serviceName());
        if (service.Status != ServiceControllerStatus.Stopped)
        {
            if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
            try
            {
                service.WaitForStatus(ServiceControllerStatus.Stopped, StopTimeout);
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                // A hung Apollo can ignore the stop request. Its service host gives up once Sunshine.exe exits.
                foreach (var process in Process.GetProcessesByName("sunshine"))
                {
                    using (process) process.Kill(entireProcessTree: true);
                }
                service.WaitForStatus(ServiceControllerStatus.Stopped, StopTimeout);
            }
        }
        service.Start();
    }

    /// <summary>Apollo's install folder, from the service's registered program path.</summary>
    public string? InstallFolder()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{_serviceName()}");
        if (key?.GetValue("ImagePath") is not string imagePath) return null;
        var exe = imagePath.Trim();
        exe = exe.StartsWith('"') ? exe[1..exe.IndexOf('"', 1)] : exe.Split(' ')[0];
        var folder = Path.GetDirectoryName(Environment.ExpandEnvironmentVariables(exe));
        // The service program lives in <Apollo>\tools.
        if (folder is not null && string.Equals(Path.GetFileName(folder), "tools", StringComparison.OrdinalIgnoreCase))
            folder = Path.GetDirectoryName(folder);
        return folder;
    }

    public string ConfigFile() =>
        Path.Combine(InstallFolder() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Apollo"), "config", "sunshine.conf");
}
