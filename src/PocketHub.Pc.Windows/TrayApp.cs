namespace PocketHub.Pc.Windows;

/// <summary>Runs the app: the window, the tray icon and the engine behind them.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly AppController _app;
    private readonly MainForm _form;
    private readonly NotifyIcon _icon;
    private readonly Icon _iconImage;
    private readonly Icon _windowIcon;
    private bool _lastBalloonIsIdleWarning;

    public TrayApp(FileLog log, bool startMinimized)
    {
        _iconImage = Theme.AppIcon(SystemInformation.SmallIconSize.Width);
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
            Icon = _iconImage,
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
            _iconImage.Dispose();
            _windowIcon.Dispose();
        }
        base.Dispose(disposing);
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
