using System.Diagnostics;

namespace PocketHub.Pc.Windows;

/// <summary>
/// Replaces the running program with a downloaded, already verified one. Windows lets a running .exe be renamed but
/// not overwritten, so the old one moves aside, the new one takes its name, and the new copy starts and takes over.
/// </summary>
internal static class SelfUpdate
{
    public static string DownloadPath => Path.Combine(AppPaths.Folder, "update", "PocketHubPc.exe");

    private static string OldPath(string exe) => Path.ChangeExtension(exe, ".old.exe");

    /// <summary>Removes the previous version left behind by the last update. Call at start-up.</summary>
    public static void CleanUp()
    {
        try
        {
            // Leftovers from the last update, or from one that was interrupted (a half download is never kept).
            var old = OldPath(WindowsSetup.ExePath);
            if (File.Exists(old)) File.Delete(old);
            if (File.Exists(DownloadPath)) File.Delete(DownloadPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still in use or locked; next start tries again.
        }
    }

    /// <summary>Swaps in the new program. Returns false (and puts everything back) if a step fails.</summary>
    public static bool Install(string newExe, Action<string> log)
    {
        var exe = WindowsSetup.ExePath;
        var old = OldPath(exe);
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"Update: couldn't move the running program aside: {e.Message}");
            return false;
        }
        try
        {
            File.Move(newExe, exe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"Update: couldn't put the new program in place: {e.Message}");
            File.Move(old, exe);
            return false;
        }
        log("Update: new program in place");
        return true;
    }

    /// <summary>Starts the new copy with its window shown: through the logon task when elevated, so it stays elevated.</summary>
    public static bool StartNewCopy()
    {
        if (WindowsSetup.IsElevated && WindowsSetup.TaskExists()) return WindowsSetup.StartTask(minimized: false);
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(WindowsSetup.ExePath) { UseShellExecute = true });
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
