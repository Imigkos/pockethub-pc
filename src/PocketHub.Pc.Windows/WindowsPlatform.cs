using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;

namespace PocketHub.Pc.Windows;

internal sealed class WindowsPower : IPowerControl
{
    public void Sleep() => Native.Sleep();
    public TimeSpan? TotalSleep => Native.TotalSleep();
}

internal sealed class WindowsApolloProcesses : IApolloProcesses
{
    public IReadOnlyList<ApolloProcess> Running()
    {
        var running = new List<ApolloProcess>();
        foreach (var process in Process.GetProcessesByName("sunshine"))
        {
            using (process)
            {
                DateTimeOffset? started = null;
                try
                {
                    started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // Apollo runs as the system; only the elevated app may read this. The id is enough.
                }
                catch (InvalidOperationException)
                {
                    continue; // exited in between
                }
                running.Add(new ApolloProcess(process.Id, started));
            }
        }
        return running;
    }
}

internal static class TailscaleProgram
{
    public static TailscaleCli Create() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"));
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

/// <summary>The game is the process behind the foreground window; ending it ends its children too.</summary>
internal sealed class WindowsGameProcesses : IGameProcesses
{
    public GameProcess? Foreground()
    {
        var window = Native.GetForegroundWindow();
        if (window == IntPtr.Zero) return null;
        Native.GetWindowThreadProcessId(window, out var pid);
        return pid == 0 ? null : Find((int)pid);
    }

    public double? ForegroundCoverage() => Native.Coverage(Native.GetForegroundWindow());

    public GameProcess? Find(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return Describe(process);
        }
        catch (ArgumentException)
        {
            return null; // exited in between
        }
    }

    public bool IsAlive(GameProcess game)
    {
        using var process = Open(game);
        return process is not null;
    }

    public bool IsResponding(GameProcess game)
    {
        using var process = Open(game);
        if (process is null) return true;
        var window = process.MainWindowHandle;
        // IsHungAppWindow doesn't wait on the window, unlike Process.Responding.
        return window == IntPtr.Zero || !Native.IsHungAppWindow(window);
    }

    public bool Kill(GameProcess game)
    {
        using var process = Open(game);
        if (process is null) return true;
        process.Kill(entireProcessTree: true);
        return process.WaitForExit(TimeSpan.FromSeconds(10));
    }

    /// <summary>The same process as [game] (same id and start time), or null when it has exited.</summary>
    private static Process? Open(GameProcess game)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(game.Pid);
            if (!process.HasExited && Started(process) == game.StartedAt) return process;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        process?.Dispose();
        return null;
    }

    private static GameProcess? Describe(Process process)
    {
        try
        {
            string? path = null;
            try
            {
                path = process.MainModule?.FileName;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Protected or 32/64-bit mismatch: the name is enough.
            }
            return new GameProcess(process.Id, process.ProcessName, Started(process), path);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static DateTimeOffset Started(Process process) => new(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
}

/// <summary>Keeps Apollo's web password encrypted for this Windows user.</summary>
internal static class WebPassword
{
    public static string Protect(string password) =>
        password.Length == 0 ? "" : Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(password), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    public static string? Unprotect(string protectedValue)
    {
        if (protectedValue.Length == 0) return null;
        try
        {
            return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(protectedValue), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
