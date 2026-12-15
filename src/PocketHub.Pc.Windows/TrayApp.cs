using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace PocketHub.Pc.Windows;

/// <summary>The tray icon and its menu. Hosts the HTTP API for as long as the app runs.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private static readonly int[] IdleChoices = [10, 20, 30, 60];

    private readonly FileLog _log;
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;
    private readonly WindowsApolloService _apollo;
    private readonly HttpClient _http = new();
    private readonly NotifyIcon _icon;
    private readonly Icon _iconImage;
    private readonly SynchronizationContext _ui;
    private WebApplication? _host;
    private PcSupervisor? _supervisor;
    private (int Port, bool Sol, int SolPort) _hostShape;
    private PairForm? _pairForm;
    private bool _lastBalloonIsIdleWarning;

    public TrayApp(FileLog log)
    {
        _log = log;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _settings = new SettingsStore(AppPaths.Settings);
        _pairing = new Pairing(_settings, TimeProvider.System);
        _apollo = new WindowsApolloService(() => _settings.Current.Apollo.ServiceName);

        _iconImage = DrawIcon();
        _icon = new NotifyIcon
        {
            Icon = _iconImage,
            Text = "PocketHub PC",
            Visible = true,
            ContextMenuStrip = new ContextMenuStrip(),
        };
        _icon.ContextMenuStrip.Opening += (_, _) => BuildMenu(_icon.ContextMenuStrip);
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowStatusBalloon();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_lastBalloonIsIdleWarning) KeepAwake();
        };

        _pairing.Paired += device => OnUi(() =>
        {
            _pairForm?.Close();
            Balloon("Handheld paired", $"{device.Name} can now see and sleep this PC.");
        });
        _settings.Changed += _ => OnUi(RestartHostIfNeeded);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _log.Info($"Started {PcApi.Version}, elevated={WindowsSetup.IsElevated}");
        StartHost();

        if (!WindowsSetup.IsElevated)
            Balloon("Finish setting up PocketHub PC", "Right-click the PocketHub icon and choose Start with Windows.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            StopHost();
            _icon.Visible = false;
            _icon.Dispose();
            Native.DestroyIcon(_iconImage.Handle);
            _iconImage.Dispose();
            _http.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---------- HTTP host ----------

    private void StartHost()
    {
        var settings = _settings.Current;
        _hostShape = (settings.Port, settings.SolCompat.Enabled, settings.SolCompat.Port);
        try
        {
            var platform = new PcPlatform(
                new HttpApolloProbe(_http, () => _settings.Current.Apollo.ServerInfoUrl),
                _apollo,
                new WindowsPower(),
                new WindowsUserActivity(),
                TimeProvider.System);
            var host = PcApi.Build(_settings, _pairing, platform, IPAddress.IPv6Any,
                logging: l => l.AddProvider(new FileLoggerProvider(_log)));
            host.StartAsync().GetAwaiter().GetResult();
            _host = host;
            _supervisor = host.Services.GetRequiredService<PcSupervisor>();
            _supervisor.IdleSleepWarning += _ => OnUi(() =>
                Balloon("PC sleeps in a minute", "The stream ended and nobody is using the PC. Click here to keep it awake.", idleWarning: true));
            _supervisor.ApolloRecovered += action => OnUi(() =>
                Balloon("Apollo restarted", action == WatchdogAction.StartService
                    ? "Apollo was stopped, so PocketHub started it again."
                    : "Apollo stopped answering, so PocketHub restarted it."));
            _supervisor.Sleeping += reason => _log.Info($"Sleeping, asked by {reason}");
        }
        catch (Exception e)
        {
            _log.Write("error", "host", e.ToString());
            _host = null;
            _supervisor = null;
            var ports = settings.SolCompat.Enabled ? $"{settings.Port} or {settings.SolCompat.Port}" : settings.Port.ToString();
            Balloon("PocketHub PC can't listen", $"Port {ports} is in use. If SOL (sol.exe) still runs, close it and restart PocketHub PC.");
        }
    }

    private void StopHost()
    {
        var host = _host;
        _host = null;
        _supervisor = null;
        if (host is null) return;
        try
        {
            host.StopAsync().GetAwaiter().GetResult();
        }
        finally
        {
            host.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private void RestartHostIfNeeded()
    {
        var s = _settings.Current;
        if (_host is not null && _hostShape == (s.Port, s.SolCompat.Enabled, s.SolCompat.Port)) return;
        StopHost();
        StartHost();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        _log.Info("Resumed from sleep");
        _supervisor?.NoteResume();
    }

    // ---------- Menu ----------

    private void BuildMenu(ContextMenuStrip menu)
    {
        var settings = _settings.Current;
        menu.Items.Clear();

        menu.Items.Add(new ToolStripMenuItem($"PocketHub PC {PcApi.Version}") { Enabled = false });
        menu.Items.Add(new ToolStripMenuItem(StatusText()) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Pair a handheld…", null, (_, _) => ShowPairForm());
        var devices = new ToolStripMenuItem("Paired handhelds");
        if (settings.Devices.Count == 0)
            devices.DropDownItems.Add(new ToolStripMenuItem("None yet") { Enabled = false });
        foreach (var device in settings.Devices)
        {
            var item = new ToolStripMenuItem($"{device.Name}  (paired {device.PairedAt.LocalDateTime:d})");
            item.DropDownItems.Add("Remove", null, (_, _) => _pairing.Revoke(device.Id));
            devices.DropDownItems.Add(item);
        }
        menu.Items.Add(devices);
        menu.Items.Add(new ToolStripSeparator());

        if (_supervisor?.IdleSleep.SleepAt is { } sleepAt)
            menu.Items.Add($"Keep awake (sleeps at {sleepAt.LocalDateTime:t})", null, (_, _) => KeepAwake());

        var idle = new ToolStripMenuItem("Sleep after a stream ends");
        idle.DropDownItems.Add(new ToolStripMenuItem("Never", null, (_, _) =>
            _settings.Update(s => s with { AutoSleep = s.AutoSleep with { Enabled = false } }))
        { Checked = !settings.AutoSleep.Enabled });
        foreach (var minutes in IdleChoices)
        {
            idle.DropDownItems.Add(new ToolStripMenuItem($"After {minutes} idle minutes", null, (_, _) =>
                _settings.Update(s => s with { AutoSleep = new AutoSleepSettings { Enabled = true, IdleMinutes = minutes } }))
            { Checked = settings.AutoSleep.Enabled && settings.AutoSleep.IdleMinutes == minutes });
        }
        menu.Items.Add(idle);

        menu.Items.Add(new ToolStripMenuItem("Restart Apollo if it stops answering", null, (_, _) =>
            _settings.Update(s => s with { Apollo = s.Apollo with { WatchdogEnabled = !s.Apollo.WatchdogEnabled } }))
        { Checked = settings.Apollo.WatchdogEnabled });

        var hooked = HooksInstalled();
        menu.Items.Add(new ToolStripMenuItem(hooked ? "Connected to Apollo" : "Connect to Apollo…", null, (_, _) => ConnectApollo())
        {
            Checked = hooked,
            Enabled = !hooked,
            ToolTipText = "Lets Apollo tell PocketHub when a stream starts and ends.",
        });

        var sol = new ToolStripMenuItem("UpSnap Sleep button (replaces SOL)");
        sol.DropDownItems.Add(new ToolStripMenuItem("On", null, (_, _) => ToggleSolCompat()) { Checked = settings.SolCompat.Enabled });
        sol.DropDownItems.Add(new ToolStripMenuItem($"Port {settings.SolCompat.Port}, user \"{settings.SolCompat.User}\"") { Enabled = false });
        sol.DropDownItems.Add("Copy password", null, (_, _) => Clipboard.SetText(_settings.Current.SolCompat.Password));
        menu.Items.Add(sol);
        menu.Items.Add(new ToolStripSeparator());

        var startup = WindowsSetup.IsElevated && WindowsSetup.TaskExists();
        menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup(startup)) { Checked = startup });
        menu.Items.Add("Sleep now", null, (_, _) => _supervisor?.RequestSleep(SleepReason.Tray));
        menu.Items.Add("Open log", null, (_, _) => OpenLog());
        menu.Items.Add("Quit", null, (_, _) => ExitThread());
    }

    private string StatusText()
    {
        if (_supervisor is null) return "Not listening, see the log";
        var apollo = _supervisor.Watchdog.Status;
        var apolloText = apollo.Health switch
        {
            WatchdogHealth.Missing => "Apollo not installed",
            _ when apollo.ApolloReady => "Apollo ready",
            WatchdogHealth.Recovering => "Apollo restarting",
            WatchdogHealth.GaveUp => "Apollo not answering",
            _ => "Apollo not answering yet",
        };
        var stream = _supervisor.Stream.Snapshot;
        var streamText = stream.Active
            ? $"streaming {stream.Game?.Name ?? "a game"}"
            : stream.Game is { } paused ? $"{paused.Name} paused" : "no stream";
        return $"{apolloText} · {streamText}";
    }

    private void ShowStatusBalloon() => Balloon("PocketHub PC", StatusText());

    private void ShowPairForm()
    {
        if (_pairForm is { IsDisposed: false })
        {
            _pairForm.Activate();
            return;
        }
        _pairForm = new PairForm(_pairing, _settings.Current.Port);
        _pairForm.FormClosed += (_, _) => _pairForm = null;
        _pairForm.Show();
    }

    private void KeepAwake()
    {
        _supervisor?.CancelIdleSleep();
        _lastBalloonIsIdleWarning = false;
        Balloon("Staying awake", "The PC won't sleep until after the next stream.");
    }

    private void ToggleSolCompat()
    {
        var next = _settings.Update(s => s with { SolCompat = s.SolCompat with { Enabled = !s.SolCompat.Enabled } });
        if (!next.SolCompat.Enabled) return;
        UpdateFirewall(next);
        Balloon("UpSnap Sleep is on",
            $"In UpSnap, set this PC's Sleep-On-LAN port to {next.SolCompat.Port}, turn on authorization, user \"{next.SolCompat.User}\", " +
            "and paste the password from this menu. Then close SOL.");
    }

    private void UpdateFirewall(PcSettings settings)
    {
        int[] ports = settings.SolCompat.Enabled ? [settings.Port, settings.SolCompat.Port] : [settings.Port];
        if (WindowsSetup.IsElevated) WindowsSetup.SetFirewall(ports, _log.Info);
        else WindowsSetup.RunElevatedSetup(settings);
    }

    private void ToggleStartup(bool isOn)
    {
        if (isOn)
        {
            if (!WindowsSetup.RemoveTask()) Balloon("Couldn't change startup", "See the log for details.");
            return;
        }

        if (!WindowsSetup.RunElevatedSetup(_settings.Current))
        {
            Balloon("Setup not finished", "Windows asked for permission and it wasn't given, or setup failed. See the log.");
            return;
        }
        if (WindowsSetup.IsElevated)
        {
            Balloon("PocketHub PC starts with Windows", "It will start by itself at every logon.");
            return;
        }
        // Hand over to the elevated copy started by the task, so Apollo restarts work right away.
        StopHost();
        _icon.Visible = false;
        if (!WindowsSetup.StartTask()) _log.Info("Could not start the logon task now; it runs at next logon");
        ExitThread();
    }

    // ---------- Apollo hook ----------

    private bool HooksInstalled()
    {
        try
        {
            var file = _apollo.ConfigFile();
            return File.Exists(file) && ApolloHooks.IsInstalled(File.ReadAllText(file), WindowsSetup.ExePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private void ConnectApollo()
    {
        if (!WindowsSetup.IsElevated)
        {
            MessageBox.Show("Turn on Start with Windows first. Changing Apollo's settings needs the elevated PocketHub PC.",
                "PocketHub PC", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var file = _apollo.ConfigFile();
        try
        {
            var config = File.Exists(file) ? File.ReadAllText(file) : "";
            File.WriteAllText(file + ".pockethub-backup", config);
            File.WriteAllText(file, ApolloHooks.Install(config, WindowsSetup.ExePath));
            _log.Info($"Added the Apollo hook to {file}");
        }
        catch (Exception e)
        {
            _log.Write("error", "apollo", e.ToString());
            MessageBox.Show($"Couldn't change {file}:\n{e.Message}", "PocketHub PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var answer = MessageBox.Show(
            "PocketHub added its commands to Apollo's settings (a backup is next to the file).\n\nRestart Apollo now so it picks them up? Any running stream will end.",
            "PocketHub PC", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        try
        {
            _apollo.Restart();
        }
        catch (Exception e)
        {
            _log.Write("error", "apollo", e.ToString());
            MessageBox.Show($"Couldn't restart Apollo: {e.Message}", "PocketHub PC", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---------- Helpers ----------

    private void OpenLog()
    {
        if (File.Exists(_log.Path)) Process.Start(new ProcessStartInfo(_log.Path) { UseShellExecute = true });
    }

    private void Balloon(string title, string text, bool idleWarning = false)
    {
        _lastBalloonIsIdleWarning = idleWarning;
        _icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.None);
    }

    private void OnUi(Action action) => _ui.Post(_ => action(), null);

    private static Icon DrawIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var path = new GraphicsPath();
            const int r = 8;
            path.AddArc(1, 1, r * 2, r * 2, 180, 90);
            path.AddArc(31 - r * 2, 1, r * 2, r * 2, 270, 90);
            path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(1, 31 - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(0x2B, 0x6C, 0xF0));
            g.FillPath(fill, path);
            using var font = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
            var size = g.MeasureString("P", font);
            g.DrawString("P", font, Brushes.White, (32 - size.Width) / 2, (32 - size.Height) / 2);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}
