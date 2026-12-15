using System.Drawing.Drawing2D;

namespace PocketHub.Pc.Windows;

/// <summary>Runs the app: the window, the tray icon and the engine behind them.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly AppController _app;
    private readonly MainForm _form;
    private readonly NotifyIcon _icon;
    private readonly Icon _iconImage;
    private bool _lastBalloonIsIdleWarning;

    public TrayApp(FileLog log, bool startMinimized)
    {
        _iconImage = DrawIcon();
        _app = new AppController(log, SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext());
        _form = new MainForm(_app, _iconImage);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open PocketHub PC", null, (_, _) => _form.ShowFromTray());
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
            Native.DestroyIcon(_iconImage.Handle);
            _iconImage.Dispose();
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
