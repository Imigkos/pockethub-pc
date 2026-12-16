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
internal sealed class WindowsApolloService : IApolloService, IApolloFiles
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

    /// <summary>
    /// Apollo's sunshine.conf. Looks next to the running Sunshine.exe first, then at the service's program path,
    /// then in Program Files. Returns null when none of them has a config folder.
    /// </summary>
    public string? ConfigFile()
    {
        foreach (var folder in CandidateFolders())
        {
            var config = Path.Combine(folder, "config");
            if (Directory.Exists(config)) return Path.Combine(config, "sunshine.conf");
        }
        return null;
    }

    private IEnumerable<string> CandidateFolders()
    {
        foreach (var process in Process.GetProcessesByName("sunshine"))
        {
            string? path = null;
            try
            {
                path = process.MainModule?.FileName;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Needs administrator rights; fall through to the other places.
            }
            finally
            {
                process.Dispose();
            }
            if (Path.GetDirectoryName(path) is { } dir) yield return dir;
        }

        if (ServiceFolder() is { } serviceFolder) yield return serviceFolder;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Apollo");
    }

    /// <summary>The folder of the service's program, one level up from its tools folder.</summary>
    private string? ServiceFolder()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{_serviceName()}");
        if (key?.GetValue("ImagePath") is not string imagePath) return null;
        var exe = ProgramPath(Environment.ExpandEnvironmentVariables(imagePath));
        var folder = Path.GetDirectoryName(exe);
        if (folder is not null && string.Equals(Path.GetFileName(folder), "tools", StringComparison.OrdinalIgnoreCase))
            folder = Path.GetDirectoryName(folder);
        return folder;
    }

    /// <summary>The program in a service command line, quoted or not (unquoted paths may contain spaces).</summary>
    internal static string ProgramPath(string commandLine)
    {
        var text = commandLine.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : text.Trim('"');
        }
        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text;
    }
}
