using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace PocketHub.Pc.Windows;

/// <summary>
/// One-time setup that needs administrator rights: a logon task that starts the app elevated (no UAC prompt,
/// and it may restart Apollo), a boot task that runs it without a window until then, a firewall rule for LAN and Tailscale, and Apollo's hook commands.
/// </summary>
internal static class WindowsSetup
{
    public const string TaskName = "PocketHub PC";
    public const string BootTaskName = "PocketHub PC before sign-in";
    public const string FirewallRule = "PocketHub PC";
    public const string SetupArgument = "--setup";
    public const string MinimizedArgument = "--minimized";
    public const string BeforeSignInArgument = "--before-sign-in";

    public static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("Unknown program path.");

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static bool TaskExists() => Exists(TaskName);

    private static bool Exists(string task) => Run("schtasks.exe", $"/Query /TN \"{task}\"", out _) == 0;

    /// <summary>Starts this program elevated with --setup (one UAC prompt) and waits for it. True on success.</summary>
    public static bool RunElevatedSetup(PcSettings settings) =>
        RunElevated($"{SetupArgument} {settings.Port} {(settings.SolCompat.Enabled ? settings.SolCompat.Port : 0)}");

    /// <summary>Runs this program elevated with the given arguments (one UAC prompt) and waits. True if it exits 0.</summary>
    public static bool RunElevated(string arguments)
    {
        var start = new ProcessStartInfo(ExePath, arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        try
        {
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // The user said no to the UAC prompt.
        }
    }

    /// <summary>The elevated half: --setup &lt;port&gt; &lt;upsnapPort or 0&gt;.</summary>
    public static int SetupCommand(string[] args, Action<string> log)
    {
        if (!IsElevated) return 2;
        var ports = args.Skip(1).Select(a => int.TryParse(a, out var p) ? p : 0).Where(p => p is > 0 and < 65536).ToArray();
        var ok = InstallTask(log);
        // Not counted: without it PocketHub PC still starts at sign-in, and the log says why it is missing.
        if (ok) InstallBootTask(log);
        ok &= SetFirewall(ports.Length > 0 ? ports : [47880], log);
        return ok ? 0 : 1;
    }

    public static bool RemoveTask() =>
        Delete(TaskName) & (!Exists(BootTaskName) || Delete(BootTaskName));

    private static bool Delete(string task) => Run("schtasks.exe", $"/Delete /TN \"{task}\" /F", out _) == 0;

    /// <summary>
    /// Runs the logon task now. The task always passes --minimized; a marker file asks that copy to show its window.
    /// </summary>
    public static bool StartTask(bool minimized)
    {
        if (!minimized) File.WriteAllText(ShowWindowMarker, "");
        return Run("schtasks.exe", $"/Run /TN \"{TaskName}\"", out _) == 0;
    }

    public static string ShowWindowMarker => Path.Combine(AppPaths.Folder, "show-window-once");

    /// <summary>Has the copy that runs in the tray show its window. A file, because it also reaches a copy that runs as administrator.</summary>
    public static void AskToShowWindow()
    {
        Native.LetOthersComeToFront();
        try
        {
            File.Delete(ShowWindowMarker); // Only a new file is noticed.
            using var marker = new FileStream(ShowWindowMarker, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Then the window stays in the tray.
        }
    }

    /// <summary>True (once) when another copy asked for the window to be shown.</summary>
    public static bool TakeShowWindowMarker()
    {
        if (!File.Exists(ShowWindowMarker)) return false;
        try
        {
            File.Delete(ShowWindowMarker);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return true;
    }

    /// <summary>Adds the boot task to an install that already starts with Windows but predates it. Needs administrator rights.</summary>
    public static void AddMissingBootTask(Action<string> log)
    {
        try
        {
            if (IsElevated && TaskExists() && !Exists(BootTaskName)) InstallBootTask(log);
        }
        catch (Exception e)
        {
            log($"Couldn't add the boot task: {e.Message}");
        }
    }

    private static bool InstallTask(Action<string> log) =>
        CreateTask(TaskName, "Starts PocketHub PC in the tray at logon.",
            $"<LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(UserName)}</UserId><Delay>PT10S</Delay></LogonTrigger>",
            "InteractiveToken", MinimizedArgument, log);

    /// <summary>
    /// S4U runs it as this user before anyone signs in, without storing a password. Fast startup resumes Windows rather
    /// than booting it and may skip boot triggers, so Windows' own "boot type" event (27) starts it too.
    /// </summary>
    private static bool InstallBootTask(Action<string> log)
    {
        const string query = """<QueryList><Query Id="0" Path="System"><Select Path="System">*[System[Provider[@Name='Microsoft-Windows-Kernel-Boot'] and EventID=27]]</Select></Query></QueryList>""";
        return CreateTask(BootTaskName, "Runs PocketHub PC without a window until someone signs in, so the handheld can reach the PC.",
            $"<BootTrigger><Enabled>true</Enabled></BootTrigger><EventTrigger><Enabled>true</Enabled><Subscription>{SecurityElement.Escape(query)}</Subscription></EventTrigger>",
            "S4U", $"{BeforeSignInArgument} \"{AppPaths.Folder}\"", log);
    }

    private static string UserName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }
    }

    private static bool CreateTask(string name, string description, string triggers, string logonType, string arguments, Action<string> log)
    {
        var user = SecurityElement.Escape(UserName);
        // XML rather than schtasks flags: only XML can lift the default 3-day run limit and the battery rules.
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{SecurityElement.Escape(description)}</Description></RegistrationInfo>
              <Triggers>{triggers}</Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>{logonType}</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{SecurityElement.Escape(ExePath)}</Command><Arguments>{SecurityElement.Escape(arguments)}</Arguments></Exec>
              </Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), $"pockethub-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            var code = Run("schtasks.exe", $"/Create /TN \"{name}\" /XML \"{file}\" /F", out var output);
            log($"schtasks create {name}: {code} {output}");
            return code == 0;
        }
        finally
        {
            File.Delete(file);
        }
    }

    public static bool SetFirewall(int[] ports, Action<string> log)
    {
        Run("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRule}\"", out _);
        var code = Run("netsh.exe",
            $"advfirewall firewall add rule name=\"{FirewallRule}\" dir=in action=allow protocol=TCP " +
            $"localport={string.Join(',', ports)} remoteip=LocalSubnet,100.64.0.0/10,fd7a:115c:a1e0::/48 profile=any",
            out var output);
        log($"netsh add rule: {code} {output}");
        return code == 0;
    }

    private static int Run(string file, string arguments, out string output)
    {
        var start = new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        output = (stdout.Result + stderr.Result).Trim();
        return process.ExitCode;
    }
}
