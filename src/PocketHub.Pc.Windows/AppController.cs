using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace PocketHub.Pc.Windows;

/// <summary>
/// The app's engine, without any UI: hosts the HTTP API and carries out what the window and tray ask for.
/// Events are raised on the UI thread.
/// </summary>
internal sealed class AppController : IDisposable
{
    private readonly SynchronizationContext _ui;
    private readonly HttpClient _http = new();
    private readonly System.Threading.Timer _updateTimer;
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(12);
    private WebApplication? _host;
    private GameControl? _games;
    private bool? _startsWithWindows;
    private (int Port, bool Sol, int SolPort) _hostShape;

    public AppController(FileLog log, SynchronizationContext ui)
    {
        Log = log;
        _ui = ui;
        // First, so the settings are read after the copy from before sign-in made its last change to them.
        TakeOver(SettingsStore.Peek(AppPaths.Settings));
        Settings = new SettingsStore(AppPaths.Settings);
        Pairing = new Pairing(Settings, TimeProvider.System);
        Apollo = new WindowsApolloService(() => Settings.Current.Apollo.ServiceName);
        ApolloWeb = new ApolloWebClient(() => Settings.Current.Apollo.WebUrl, SavedWebLogin);

        Pairing.Paired += device => OnUi(() => Notify?.Invoke("Handheld paired", $"{device.Name} can now see and sleep this PC.", false));
        Pairing.Unpaired += device => OnUi(() => Notify?.Invoke("Handheld removed", $"{device.Name} forgot this PC.", false));
        Settings.Changed += _ => OnUi(RestartHostIfNeeded);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        Log.Info($"Started {PcApi.Version}, elevated={WindowsSetup.IsElevated}, path={WindowsSetup.ExePath}");
        SelfUpdate.CleanUp();
        // Installs from before the boot task existed get it on their first start as administrator, without a prompt.
        Task.Run(() => WindowsSetup.AddMissingBootTask(Log.Info));
        StartHost();
        UpdatePlayniteAddon();
        // First check a minute after start, then twice a day. Costs one small request when idle.
        _updateTimer = new System.Threading.Timer(_ => OnUi(() => _ = CheckForUpdateAsync(quiet: true)), null, TimeSpan.FromMinutes(1), UpdateCheckInterval);
    }

    // ---------- Updates ----------

    public UpdateInfo? AvailableUpdate { get; private set; }
    public string UpdateStatus { get; private set; } = "";
    public bool UpdateBusy { get; private set; }

    /// <summary>Raised on the UI thread when the update status text changes.</summary>
    public event Action? UpdateChanged;

    public async Task<string?> SaveUpdateSettingsAsync(string bridgeUrl, string readToken)
    {
        bridgeUrl = bridgeUrl.Trim().TrimEnd('/');
        readToken = readToken.Trim();
        if (bridgeUrl.Length > 0)
        {
            try
            {
                await UpdateClient.ValidateBridgeAsync(bridgeUrl);
            }
            catch (UpdateException e)
            {
                return e.Message;
            }
        }
        Settings.Update(s => s with { Update = new UpdateSettings { BridgeUrl = bridgeUrl, ReadToken = readToken } });
        Log.Info($"Update: saved bridge {bridgeUrl}");
        await CheckForUpdateAsync(quiet: false);
        return null;
    }

    public async Task CheckForUpdateAsync(bool quiet)
    {
        var settings = Settings.Current.Update;
        if (UpdateBusy) return;
        if (!settings.IsConfigured)
        {
            SetUpdateStatus("Enter hserver's bridge address and read token to get updates.");
            return;
        }
        UpdateBusy = true;
        SetUpdateStatus("Checking…");
        try
        {
            var info = await new UpdateClient(_http).CheckAsync(settings);
            AvailableUpdate = info.IsNewerThan(PcApi.Version) ? info : null;
            Log.Info($"Update check: latest {info.Version} ({info.Size} bytes), running {PcApi.Version}");
            SetUpdateStatus(AvailableUpdate is null
                ? $"Up to date ({PcApi.Version}). Checked {DateTime.Now:t}."
                : $"Version {info.Version} is ready to install.");
            if (AvailableUpdate is not null && quiet)
                Notify?.Invoke("Update available", $"PocketHub PC {info.Version} is ready. Open the window to install it.", false);
        }
        catch (UpdateException e)
        {
            AvailableUpdate = null;
            SetUpdateStatus(e.Message);
            Log.Info($"Update check: {e.Message}");
        }
        catch (Exception e)
        {
            AvailableUpdate = null;
            SetUpdateStatus("Update check failed (see the log).");
            Log.Write("error", "update", e.ToString());
        }
        finally
        {
            UpdateBusy = false;
            UpdateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Downloads and installs the available update. True when the new copy is starting and this one should quit.
    /// The download, the server stop and the file swap run off the UI thread, so the window keeps answering.
    /// </summary>
    public async Task<bool> InstallUpdateAsync()
    {
        if (AvailableUpdate is not { } info || UpdateBusy) return false;
        UpdateBusy = true;
        var stopped = false;
        try
        {
            Log.Info($"Update: downloading {info.Version} ({info.Size} bytes) from {Settings.Current.Update.BridgeUrl}");
            SetUpdateStatus($"Downloading {info.Version}…");
            var lastPercent = -1;
            var progress = new Progress<double>(p =>
            {
                var percent = Math.Clamp((int)Math.Round(p * 100), 0, 100);
                if (percent == lastPercent) return;
                lastPercent = percent;
                SetUpdateStatus($"Downloading {info.Version}… {percent}%");
            });
            var update = Settings.Current.Update;
            await Task.Run(() => new UpdateClient(_http).DownloadAsync(update, info, SelfUpdate.DownloadPath, progress));
            Log.Info("Update: download complete and its SHA-256 matches");

            SetUpdateStatus("Installing…");
            stopped = true;
            await Task.Run(StopHost);
            Log.Info("Update: server stopped, swapping the program");
            if (!await Task.Run(() => SelfUpdate.Install(SelfUpdate.DownloadPath, Log.Info)))
            {
                SetUpdateStatus("Couldn't replace the program (see the log). Is the folder writable?");
                return false;
            }
            if (!SelfUpdate.StartNewCopy())
            {
                Log.Info("Update: couldn't start the new copy");
                SetUpdateStatus($"Installed {info.Version}. Start PocketHub PC again to use it.");
                return false;
            }
            stopped = false;
            Log.Info($"Updated to {info.Version}; handing over to the new copy");
            return true;
        }
        catch (UpdateException e)
        {
            Log.Info($"Update: {e.Message}");
            SetUpdateStatus(e.Message);
            return false;
        }
        catch (Exception e)
        {
            Log.Write("error", "update", e.ToString());
            SetUpdateStatus("The update failed (see the log).");
            return false;
        }
        finally
        {
            // Whatever failed after the server stopped, bring it back so the handheld can still reach the PC.
            if (stopped && _host is null) StartHost();
            UpdateBusy = false;
            UpdateChanged?.Invoke();
        }
    }

    private void SetUpdateStatus(string text)
    {
        UpdateStatus = text;
        UpdateChanged?.Invoke();
    }

    public FileLog Log { get; }
    public SettingsStore Settings { get; }
    public Pairing Pairing { get; }
    public WindowsApolloService Apollo { get; }
    public ApolloWebClient ApolloWeb { get; }
    public PcSupervisor? Supervisor { get; private set; }
    /// <summary>What streams, as the handheld is told: a game that was quit on the PC no longer counts. Null while the host isn't running.</summary>
    public StatusStream? Stream => Supervisor is { } supervisor ? StatusStream.Of(supervisor.Stream.Snapshot, _games) : null;
    public PlayniteStore? Playnite { get; private set; }
    /// <summary>The game library the handhelds browse, for the window's box art. Null while the host isn't running.</summary>
    public AppLibrary? Library { get; private set; }
    public string? HostError { get; private set; }

    /// <summary>Title, text, and whether clicking it should keep the PC awake.</summary>
    public event Action<string, string, bool>? Notify;

    public void Dispose()
    {
        _updateTimer.Dispose();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        StopHost();
        ApolloWeb.Dispose();
        _http.Dispose();
    }

    // ---------- Apollo web login (one-tap launch and force close) ----------

    private ApolloWebLogin? SavedWebLogin()
    {
        var apollo = Settings.Current.Apollo;
        if (!apollo.HasWebLogin) return null;
        return WebPassword.Unprotect(apollo.WebPasswordProtected) is { } password ? new ApolloWebLogin(apollo.WebUser, password) : null;
    }

    /// <summary>
    /// True when a login is saved that this Windows account can't read, as after importing another PC's settings.
    /// To the handheld that is the same as no login.
    /// </summary>
    public bool ApolloLoginUnreadable => Settings.Current.Apollo.HasWebLogin && SavedWebLogin() is null;

    /// <summary>Signs in to Apollo with [user] and [password] and saves them when Apollo accepts. Returns an error or null.</summary>
    public async Task<string?> SaveApolloLoginAsync(string user, string password)
    {
        user = user.Trim();
        if (user.Length == 0 || password.Length == 0) return "Enter the user name and password you use for Apollo's web page.";
        var result = await ApolloWeb.TestLoginAsync(new ApolloWebLogin(user, password), CancellationToken.None);
        if (!result.Ok) return result.Message ?? "Apollo didn't accept that login.";
        Settings.Update(s => s with { Apollo = s.Apollo with { WebUser = user, WebPasswordProtected = WebPassword.Protect(password) } });
        Log.Info("Saved Apollo's web login");
        return null;
    }

    public void ForgetApolloLogin() =>
        Settings.Update(s => s with { Apollo = s.Apollo with { WebUser = "", WebPasswordProtected = "" } });

    // ---------- Playnite add-on ----------

    public enum PlayniteState { NoPlaynite, NotAdded, WaitingForPlaynite, Closed, Connected }

    public PlayniteState PlayniteAddonState()
    {
        if (Playnite?.Connected == true) return PlayniteState.Connected;
        if (PlayniteSetup.ExtensionsFolder() is not { } folder) return PlayniteState.NoPlaynite;
        if (PlayniteAddon.InstalledVersion(folder) is null) return PlayniteState.NotAdded;
        return Playnite?.Games > 0 ? PlayniteState.Closed : PlayniteState.WaitingForPlaynite;
    }

    /// <summary>Copies the add-on into Playnite, which loads it when it next starts. Returns an error or null.</summary>
    public string? AddToPlaynite()
    {
        if (PlayniteSetup.ExtensionsFolder() is not { } folder) return "Couldn't find Playnite on this PC. Start Playnite once, then try again.";
        try
        {
            PlayniteAddon.Install(folder, PlayniteSetup.Files());
            Log.Info($"Playnite: put add-on {PlayniteSetup.CarriedVersion} in {folder}");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("error", "playnite", e.ToString());
            return $"Couldn't add PocketHub to Playnite: {e.Message}";
        }
    }

    /// <summary>Once added, the add-on follows this program's version. Playnite picks it up when it next starts.</summary>
    private void UpdatePlayniteAddon()
    {
        if (PlayniteSetup.ExtensionsFolder() is { } folder && PlayniteAddon.InstalledVersion(folder) is { } installed
            && installed != PlayniteSetup.CarriedVersion) AddToPlaynite();
    }

    // ---------- HTTP host ----------

    /// <summary>Has the copy that ran before sign-in quit. True when there was one and its port is free now.</summary>
    private bool TakeOver(PcSettings settings)
    {
        var taken = false;
        OffUi(async () => taken = await HandOver.TakeOverAsync(settings));
        if (taken) Log.Info("Took over from the copy that ran before sign-in");
        return taken;
    }

    private void StartHost(bool retry = true)
    {
        var settings = Settings.Current;
        _hostShape = (settings.Port, settings.SolCompat.Enabled, settings.SolCompat.Port);
        try
        {
            var platform = new PcPlatform(
                new HttpApolloProbe(_http, () => Settings.Current.Apollo.ServerInfoUrl),
                Apollo,
                new WindowsPower(),
                new WindowsUserActivity(),
                TimeProvider.System,
                Apollo,
                ApolloWeb,
                new WindowsGameProcesses(),
                new WindowsApolloProcesses(),
                new StreamStateFile(AppPaths.Folder),
                DownloadMonitor.SystemReceived,
                TailscaleProgram.Create());
            var host = PcApi.Build(Settings, Pairing, platform, IPAddress.IPv6Any,
                logging: l => l.AddProvider(new FileLoggerProvider(Log)));
            // Started and stopped off the UI thread. Started from it, the hosted services' awaits would come back to the
            // UI thread, and a stop that waits for them there (Restart as administrator, Quit) would never finish.
            OffUi(() => host.StartAsync());
            _host = host;
            HostError = null;
            var supervisor = host.Services.GetRequiredService<PcSupervisor>();
            supervisor.IdleSleepWarning += _ => OnUi(() => Notify?.Invoke(
                "PC sleeps in a minute", "Nobody is using the PC. Click here to keep it awake.", true));
            supervisor.ApolloRecovered += action => OnUi(() => Notify?.Invoke("Apollo restarted",
                action == WatchdogAction.StartService
                    ? "Apollo was stopped, so PocketHub started it again."
                    : "Apollo stopped answering, so PocketHub restarted it.", false));
            supervisor.Sleeping += reason => Log.Info($"Sleeping, asked by {reason}");
            supervisor.SleepFailed += _ => OnUi(() => Notify?.Invoke(
                "The PC didn't go to sleep", "Windows refused. Another program may be keeping it awake; the log has the reason.", false));
            supervisor.IdleSleepCancelled += by =>
            {
                if (by == IdleSleepCanceller.Handheld)
                    OnUi(() => Notify?.Invoke("Staying awake", "Your handheld stopped the sleep. The PC stays on until after the next stream.", false));
            };
            _games = host.Services.GetRequiredService<GameControl>();
            Supervisor = supervisor;
            Library = host.Services.GetRequiredService<AppLibrary>();
            Playnite = host.Services.GetRequiredService<PlayniteStore>();
        }
        catch (Exception e)
        {
            // The copy from before sign-in may have started listening just after the first look.
            if (retry && TakeOver(settings))
            {
                StartHost(retry: false);
                return;
            }
            Log.Write("error", "host", e.ToString());
            _host = null;
            Supervisor = null;
            _games = null;
            Library = null;
            Playnite = null;
            var ports = settings.SolCompat.Enabled ? $"{settings.Port} or {settings.SolCompat.Port}" : settings.Port.ToString();
            HostError = $"Can't listen on port {ports}. If SOL (sol.exe) still runs, close it, then restart PocketHub PC.";
            Notify?.Invoke("PocketHub PC can't listen", HostError, false);
        }
    }

    private void StopHost()
    {
        var host = _host;
        _host = null;
        Supervisor = null;
        _games = null;
        Library = null;
        Playnite = null;
        if (host is null) return;
        var watch = Stopwatch.StartNew();
        try
        {
            OffUi(() => host.StopAsync());
        }
        catch (Exception e)
        {
            Log.Write("warn", "host", e.Message);
        }
        finally
        {
            try
            {
                OffUi(() => host.DisposeAsync().AsTask());
            }
            catch (Exception e)
            {
                Log.Write("warn", "host", e.Message);
            }
        }
        Log.Info($"Server stopped in {watch.ElapsedMilliseconds} ms");
    }

    /// <summary>Runs [work] on the thread pool and waits, so none of its awaits need the (blocked) UI thread.</summary>
    private static void OffUi(Func<Task> work) => Task.Run(work).GetAwaiter().GetResult();

    private void RestartHostIfNeeded()
    {
        var s = Settings.Current;
        if (_host is not null && _hostShape == (s.Port, s.SolCompat.Enabled, s.SolCompat.Port)) return;
        StopHost();
        StartHost();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        Log.Info("Resumed from sleep");
        Supervisor?.NoteResume();
    }

    // ---------- Status ----------

    public string AutoSleepText()
    {
        var settings = Settings.Current.AutoSleep;
        if (!settings.Enabled) return "Off";
        if (Supervisor?.IdleSleep.SleepAt is { } at) return $"Sleeps at {at.LocalDateTime:t} unless someone uses the PC";
        if (Supervisor?.IdleSleep.WaitingForDownload == true) return "after the download finishes";
        return $"{settings.IdleMinutes} idle minutes after a stream ends";
    }

    // ---------- Actions ----------

    public void KeepAwake()
    {
        Supervisor?.CancelIdleSleep();
        Notify?.Invoke("Staying awake", "The PC won't sleep until after the next stream.", false);
    }

    public void SleepNow() => Supervisor?.RequestSleep(SleepReason.Tray);

    /// <summary>Whether the logon task exists. Asking Windows starts a program, so the answer is kept until something may have changed it.</summary>
    public bool StartsWithWindows() => _startsWithWindows ??= WindowsSetup.TaskExists();

    /// <summary>Has the next <see cref="StartsWithWindows"/> ask Windows again.</summary>
    public void RecheckStartsWithWindows() => _startsWithWindows = null;

    /// <summary>Creates the logon and boot tasks and the firewall rule (one UAC prompt). Returns an error message or null.</summary>
    public string? EnableStartWithWindows()
    {
        Log.Info("Setting up Start with Windows");
        var result = WindowsSetup.IsElevated
            ? WindowsSetup.SetupCommand(SetupArgs(Settings.Current), Log.Info) == 0
            : WindowsSetup.RunElevatedSetup(Settings.Current);
        RecheckStartsWithWindows();
        Log.Info($"Start with Windows setup: {(result ? "done" : "failed or cancelled")}");
        return result ? null : "Setup didn't finish. Windows asked for permission and it wasn't given, or setup failed (see the log).";
    }

    public string? DisableStartWithWindows()
    {
        var ok = WindowsSetup.IsElevated ? WindowsSetup.RemoveTask() : WindowsSetup.RunElevated("--remove-task");
        RecheckStartsWithWindows();
        Log.Info($"Remove Start with Windows: {ok}");
        return ok ? null : "Couldn't remove the logon task (see the log).";
    }

    public string? SetSolCompat(bool enabled)
    {
        var next = Settings.Update(s => s with { SolCompat = s.SolCompat with { Enabled = enabled } });
        if (!enabled) return null;
        int[] ports = [next.Port, next.SolCompat.Port];
        var ok = WindowsSetup.IsElevated
            ? WindowsSetup.SetFirewall(ports, Log.Info)
            : WindowsSetup.RunElevatedSetup(next);
        return ok ? null : "UpSnap sleep is on, but the firewall rule wasn't updated, so UpSnap may not reach the PC.";
    }

    public bool HooksInstalled()
    {
        try
        {
            var file = Apollo.ConfigFile();
            return file is not null && File.Exists(file) && ApolloHooks.IsInstalled(File.ReadAllText(file), WindowsSetup.ExePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>Adds the hook to Apollo's config, keeping a backup. Returns an error message or null.</summary>
    public string? ConnectApollo()
    {
        if (!WindowsSetup.IsElevated)
            return "Changing Apollo's settings needs PocketHub PC running as administrator. Turn on Start with Windows, then use Restart as administrator.";
        var file = Apollo.ConfigFile();
        if (file is null)
            return "Couldn't find Apollo's config folder. Is Apollo installed, and is it running?";
        try
        {
            var config = File.Exists(file) ? File.ReadAllText(file) : "";
            File.WriteAllText(file + ".pockethub-backup", config);
            File.WriteAllText(file, ApolloHooks.Install(config, WindowsSetup.ExePath));
            Log.Info($"Added the Apollo hook to {file}");
            return null;
        }
        catch (Exception e)
        {
            Log.Write("error", "apollo", e.ToString());
            return $"Couldn't change {file}: {e.Message}";
        }
    }

    public string? RestartApollo()
    {
        try
        {
            Apollo.Restart();
            return null;
        }
        catch (Exception e)
        {
            Log.Write("error", "apollo", e.ToString());
            return $"Couldn't restart Apollo: {e.Message}";
        }
    }

    /// <summary>Starts the elevated copy through the logon task. The caller then quits this copy.</summary>
    public bool StartElevatedCopy()
    {
        StopHost();
        var ok = WindowsSetup.StartTask(minimized: false);
        Log.Info($"Starting elevated copy: {ok}");
        if (!ok) StartHost();
        return ok;
    }

    public void OpenLog()
    {
        if (File.Exists(Log.Path)) Process.Start(new ProcessStartInfo(Log.Path) { UseShellExecute = true });
    }

    private static string[] SetupArgs(PcSettings s) =>
        [WindowsSetup.SetupArgument, s.Port.ToString(), (s.SolCompat.Enabled ? s.SolCompat.Port : 0).ToString()];

    private void OnUi(Action action) => _ui.Post(_ =>
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log.Write("error", "ui", e.ToString());
        }
    }, null);
}
