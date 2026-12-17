namespace PocketHub.Pc.Windows;

/// <summary>Runs the app: the window, the tray icon and the engine behind them.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly AppController _app;
    private readonly MainForm _form;
    private readonly NotifyIcon _icon;
    private readonly Icon[] _trayIcons;
    private readonly Icon _windowIcon;
    private readonly System.Windows.Forms.Timer _trayState;
    private TrayState _shown = (TrayState)(-1);
    private bool _lastBalloonIsIdleWarning;

    public TrayApp(FileLog log, bool startMinimized)
    {
        var traySize = SystemInformation.SmallIconSize.Width;
        _trayIcons = [Theme.AppIcon(traySize, "tray"), Theme.AppIcon(traySize, "tray-live"), Theme.AppIcon(traySize, "tray-alert")];
        _windowIcon = Theme.AppIcon(256); // The window picks its title bar and taskbar sizes from this one.
        _app = new AppController(log, SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext());
        _form = new MainForm(_app, _windowIcon);

        var menu = new ContextMenuStrip { Renderer = new MidnightMenuRenderer(), Font = Theme.Body, ShowImageMargin = false };
        var open = menu.Items.Add("Open PocketHub PC", null, (_, _) => _form.ShowFromTray());
        open.Font = Theme.Strong;
        menu.Items.Add("Sleep now", null, (_, _) => _app.SleepNow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());
        _icon = new NotifyIcon
        {
            Icon = _trayIcons[0],
            Text = "PocketHub PC",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _form.ShowFromTray();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (_lastBalloonIsIdleWarning) _app.KeepAwake();
            else _form.ShowFromTray();
        };

        _app.Notify += Balloon;
        _form.HiddenToTrayFirstTime += () =>
            Balloon("Still running", "PocketHub PC keeps running in the tray. Right-click the icon to quit.", false);

        // The tray icon carries a lime dot while a stream runs and a salmon one when something needs a look. One cheap
        // check every few seconds; the icon only changes when the state does.
        _trayState = new System.Windows.Forms.Timer { Interval = 4000 };
        _trayState.Tick += (_, _) => ShowTrayState();
        _trayState.Start();
        ShowTrayState();

        if (!startMinimized) _form.ShowFromTray();
        else if (_app.HostError is { } error) Balloon("PocketHub PC can't listen", error, false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icon.Visible = false;
            _icon.Dispose();
            _form.PrepareToQuit();
            _form.Dispose();
            _app.Dispose();
            _trayState.Dispose();
            foreach (var icon in _trayIcons) icon.Dispose();
            _windowIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    private enum TrayState { Ready, Live, Alert }

    private void ShowTrayState()
    {
        var supervisor = _app.Supervisor;
        var stream = supervisor?.Stream.Snapshot;
        var (state, text) = supervisor switch
        {
            null => (TrayState.Alert, "PocketHub PC can't listen"),
            _ when stream?.Active == true => (TrayState.Live, stream.Game is { } game ? $"Streaming {game.Name}" : "Streaming"),
            _ when supervisor.IdleSleep.SleepAt is not null => (TrayState.Alert, "PocketHub PC: sleeping soon"),
            _ when supervisor.Watchdog.Status.ApolloReady => (TrayState.Ready, "PocketHub PC: ready to stream"),
            _ => (TrayState.Alert, "PocketHub PC: Apollo isn't answering"),
        };
        // Tray tips are short: NotifyIcon refuses text past 63 characters on some Windows versions.
        text = text.Length > 63 ? text[..62] + "…" : text;
        if (_icon.Text != text) _icon.Text = text;
        if (state == _shown) return;
        _shown = state;
        _icon.Icon = _trayIcons[(int)state];
    }

    private void Quit()
    {
        _form.PrepareToQuit();
        _form.Close();
        ExitThread();
    }

    private void Balloon(string title, string text, bool idleWarning)
    {
        _lastBalloonIsIdleWarning = idleWarning;
        _icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.None);
    }
}
