namespace PocketHub.Pc.Windows;

internal static class AppPaths
{
    public static string Folder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PocketHub", "PC");

    public static string Settings => Path.Combine(Folder, "settings.json");
    public static string Log => Path.Combine(Folder, "pockethub-pc.log");
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "";
        // The boot task names the user's folder, since the profile may not be loaded that early.
        if (command == WindowsSetup.BeforeSignInArgument && args.Length > 1) AppPaths.Folder = args[1];
        var log = new FileLog(AppPaths.Log);

        if (command == ApolloHooks.HookArgument)
        {
            // Run by Apollo around each stream. Never fail: a failing prep command would block the game.
            try
            {
                var settings = SettingsStore.Peek(AppPaths.Settings);
                HookClient.SendAsync(settings, args.ElementAtOrDefault(1), Environment.GetEnvironmentVariable,
                    missed: new StreamStateFile(AppPaths.Folder), processes: new WindowsApolloProcesses()).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                log.Write("warn", "hook", e.Message);
            }
            return 0;
        }

        if (command == WindowsSetup.SetupArgument)
            return WindowsSetup.SetupCommand(args, log.Info);

        if (command == "--remove-task")
            return WindowsSetup.RemoveTask() ? 0 : 1;

        if (command == WindowsSetup.BeforeSignInArgument)
            return BeforeSignIn.Run(log);

        // Read first, so a request meant for the copy before this one doesn't stay behind.
        var showWindow = WindowsSetup.TakeShowWindowMarker() || !args.Contains(WindowsSetup.MinimizedArgument);
        using var single = TryOwnSingleInstance(askToShow: showWindow);
        if (single is null) return 0;

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            log.Write("error", "ui", e.Exception.ToString());
            MessageBox.Show($"Something went wrong:\n{e.Exception.Message}\n\nDetails are in {log.Path}",
                "PocketHub PC", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Write("error", "app", e.ExceptionObject.ToString() ?? "");

        WindowsSetup.TakeShowWindowMarker(); // The one this copy left while it waited, if the copy before it was quitting.
        var app = new TrayApp(log, startMinimized: !showWindow);
        Application.Run(app);
        log.Info("Quitting");
        ShutDown(app, log);
        single.ReleaseMutex();
        single.Dispose();
        // Nothing may keep the process alive once the window and tray icon are gone.
        Environment.Exit(0);
        return 0;
    }

    /// <summary>Cleans up, but never for long: past the deadline the process ends anyway.</summary>
    private static void ShutDown(IDisposable app, FileLog log)
    {
        var done = new ManualResetEventSlim(); // Not disposed: the deadline thread may still be waiting on it.
        var deadline = new Thread(() =>
        {
            if (done.Wait(TimeSpan.FromSeconds(8))) return;
            log.Write("warn", "app", "Shutting down took too long; ending the process");
            Environment.Exit(0);
        }) { IsBackground = true, Name = "Shutdown deadline" };
        deadline.Start();
        try
        {
            app.Dispose();
        }
        catch (Exception e)
        {
            log.Write("warn", "app", "Shutdown: " + e.Message);
        }
        done.Set();
    }

    /// <summary>
    /// One tray app per user session. Waits a few seconds for a copy that is handing over (for example to the
    /// elevated copy that Start with Windows launches). Returns null when another copy keeps running; with
    /// <paramref name="askToShow"/> that copy shows its window, so starting the app again never seems to do nothing.
    /// </summary>
    private static Mutex? TryOwnSingleInstance(bool askToShow)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, @"Local\PocketHubPc");
        }
        catch (UnauthorizedAccessException)
        {
            if (askToShow) WindowsSetup.AskToShowWindow();
            return null; // An elevated copy owns it.
        }
        try
        {
            if (mutex.WaitOne(TimeSpan.Zero)) return mutex;
            if (askToShow) WindowsSetup.AskToShowWindow();
            if (mutex.WaitOne(TimeSpan.FromSeconds(10))) return mutex;
        }
        catch (AbandonedMutexException)
        {
            return mutex; // The previous copy exited without releasing it; we own it now.
        }
        mutex.Dispose();
        return null;
    }
}
