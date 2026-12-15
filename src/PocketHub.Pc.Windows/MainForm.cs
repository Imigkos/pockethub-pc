namespace PocketHub.Pc.Windows;

/// <summary>The app window. Minimizing or closing it hides it to the tray; the app keeps running.</summary>
internal sealed class MainForm : Form
{
    private static readonly int[] IdleChoices = [10, 20, 30, 60];

    private readonly AppController _app;
    private readonly System.Windows.Forms.Timer _refresh;
    private readonly Label _apollo = Value();
    private readonly Label _stream = Value();
    private readonly Label _autoSleep = Value();
    private readonly Label _admin = Value();
    private readonly Button _restartElevated = new() { Text = "Restart as administrator", AutoSize = true, Visible = false };
    private readonly ListBox _devices = new() { Width = 360, Height = 70, IntegralHeight = false };
    private readonly Button _removeDevice = new() { Text = "Remove", AutoSize = true };
    private readonly ComboBox _idle = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly CheckBox _watchdog = new() { Text = "Restart Apollo if it stops answering", AutoSize = true };
    private readonly CheckBox _startup = new() { Text = "Start with Windows (opens in the tray)", AutoSize = true };
    private readonly Label _apolloHook = Value();
    private readonly Button _connectApollo = new() { Text = "Connect to Apollo", AutoSize = true };
    private readonly CheckBox _sol = new() { Text = "Answer UpSnap's Sleep button (replaces SOL)", AutoSize = true };
    private readonly Label _solDetails = Value();
    private readonly Button _keepAwake = new() { Text = "Keep awake", AutoSize = true, Visible = false };
    private bool _updating;
    private bool _quitting;
    private bool _toldAboutTray;

    public MainForm(AppController app, Icon icon)
    {
        _app = app;
        Text = "PocketHub PC";
        Icon = icon;
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        root.Controls.Add(Section("Status", Rows(
            ("Apollo", _apollo),
            ("Stream", _stream),
            ("Sleep after stream", _autoSleep),
            ("Administrator", Line(_admin, _restartElevated)))));

        var pair = new Button { Text = "Pair a handheld…", AutoSize = true };
        pair.Click += (_, _) => ShowPairing();
        _removeDevice.Click += (_, _) => RemoveDevice();
        root.Controls.Add(Section("Handhelds", Stack(_devices, Line(pair, _removeDevice))));

        _idle.Items.Add("Never");
        foreach (var minutes in IdleChoices) _idle.Items.Add($"After {minutes} idle minutes");
        _idle.SelectedIndexChanged += (_, _) => OnIdleChanged();
        _watchdog.CheckedChanged += (_, _) => Change(() =>
            _app.Settings.Update(s => s with { Apollo = s.Apollo with { WatchdogEnabled = _watchdog.Checked } }));
        _startup.CheckedChanged += (_, _) => Change(OnStartupChanged);
        _connectApollo.Click += (_, _) => OnConnectApollo();
        _sol.CheckedChanged += (_, _) => Change(() => ShowError(_app.SetSolCompat(_sol.Checked)));
        var copy = new Button { Text = "Copy password", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(_app.Settings.Current.SolCompat.Password);
        root.Controls.Add(Section("Settings", Stack(
            Line(new Label { Text = "Sleep after a stream ends:", AutoSize = true, Anchor = AnchorStyles.Left }, _idle),
            _watchdog,
            _startup,
            Line(_apolloHook, _connectApollo),
            _sol,
            Line(_solDetails, copy))));

        _restartElevated.Click += (_, _) => OnRestartElevated();
        _keepAwake.Click += (_, _) => _app.KeepAwake();
        var sleep = new Button { Text = "Sleep now", AutoSize = true };
        sleep.Click += (_, _) => _app.SleepNow();
        var log = new Button { Text = "Open log", AutoSize = true };
        log.Click += (_, _) => _app.OpenLog();
        root.Controls.Add(Line(_keepAwake, sleep, log));
        Controls.Add(root);

        _app.Settings.Changed += _ => BeginInvokeIfReady(RefreshAll);
        _refresh = new System.Windows.Forms.Timer { Interval = 2000 };
        _refresh.Tick += (_, _) => RefreshStatus();
        _refresh.Start();
        RefreshAll();
    }

    /// <summary>Lets Quit in the tray really close the window.</summary>
    public void PrepareToQuit() => _quitting = true;

    public void ShowFromTray()
    {
        RefreshAll();
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized) HideToTray();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quitting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        _refresh.Dispose();
        base.OnFormClosing(e);
    }

    public event Action? HiddenToTrayFirstTime;

    private void HideToTray()
    {
        Hide();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        HiddenToTrayFirstTime?.Invoke();
    }

    // ---------- Refresh ----------

    private void RefreshAll()
    {
        _updating = true;
        try
        {
            var settings = _app.Settings.Current;
            _idle.SelectedIndex = settings.AutoSleep.Enabled ? Math.Max(0, Array.IndexOf(IdleChoices, settings.AutoSleep.IdleMinutes)) + 1 : 0;
            _watchdog.Checked = settings.Apollo.WatchdogEnabled;
            _startup.Checked = _app.StartsWithWindows();
            _sol.Checked = settings.SolCompat.Enabled;
            _solDetails.Text = $"In UpSnap: Sleep-On-LAN port {settings.SolCompat.Port}, authorization on, user \"{settings.SolCompat.User}\"";

            _devices.Items.Clear();
            foreach (var device in settings.Devices)
                _devices.Items.Add(new DeviceItem(device));
            if (settings.Devices.Count == 0) _devices.Items.Add("No handheld paired yet");
            _removeDevice.Enabled = settings.Devices.Count > 0;

            var hooked = _app.HooksInstalled();
            _apolloHook.Text = hooked ? "Apollo tells PocketHub when streams start and end ✓" : "Apollo isn't connected yet";
            _connectApollo.Visible = !hooked;
        }
        finally
        {
            _updating = false;
        }
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (!Visible) return;
        _apollo.Text = _app.ApolloText();
        _stream.Text = _app.StreamText();
        _autoSleep.Text = _app.AutoSleepText();
        _keepAwake.Visible = _app.Supervisor?.IdleSleep.SleepAt is not null;
        var elevated = WindowsSetup.IsElevated;
        _admin.Text = elevated ? "Yes" : "No. Apollo restarts and Connect to Apollo need it.";
        _restartElevated.Visible = !elevated && _startup.Checked;
    }

    // ---------- Actions ----------

    private void ShowPairing()
    {
        using var form = new PairForm(_app.Pairing, _app.Settings.Current.Port);
        form.ShowDialog(this);
        RefreshAll();
    }

    private void RemoveDevice()
    {
        if (_devices.SelectedItem is not DeviceItem item)
        {
            MessageBox.Show(this, "Pick a handheld in the list first.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this, $"Remove {item.Device.Name}? It will need to pair again.", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            _app.Pairing.Revoke(item.Device.Id);
    }

    private void OnIdleChanged()
    {
        if (_updating) return;
        var index = _idle.SelectedIndex;
        _app.Settings.Update(s => s with
        {
            AutoSleep = index <= 0
                ? s.AutoSleep with { Enabled = false }
                : new AutoSleepSettings { Enabled = true, IdleMinutes = IdleChoices[index - 1] },
        });
    }

    private void OnStartupChanged()
    {
        var error = _startup.Checked ? _app.EnableStartWithWindows() : _app.DisableStartWithWindows();
        ShowError(error);
        RefreshAll();
        if (error is null && _startup.Checked && !WindowsSetup.IsElevated)
        {
            MessageBox.Show(this,
                "PocketHub PC will now start with Windows, as administrator, in the tray.\n\n" +
                "This copy isn't running as administrator, so it can't restart Apollo yet. " +
                "Use Restart as administrator, or it happens at your next sign-in.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void OnRestartElevated()
    {
        if (!_app.StartElevatedCopy())
        {
            ShowError("Couldn't start the administrator copy. It will start at your next sign-in.");
            return;
        }
        PrepareToQuit();
        Application.Exit();
    }

    private void OnConnectApollo()
    {
        if (ShowError(_app.ConnectApollo())) return;
        RefreshAll();
        var answer = MessageBox.Show(this,
            "PocketHub added its commands to Apollo's settings (a backup is next to the file).\n\n" +
            "Restart Apollo now so it picks them up? A running stream will end.",
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer == DialogResult.Yes) ShowError(_app.RestartApollo());
    }

    private void Change(Action action)
    {
        if (_updating) return;
        action();
    }

    private bool ShowError(string? error)
    {
        if (error is null) return false;
        MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return true;
    }

    private void BeginInvokeIfReady(Action action)
    {
        if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
    }

    // ---------- Layout helpers ----------

    private static Label Value() => new() { AutoSize = true, MaximumSize = new Size(420, 0), Anchor = AnchorStyles.Left };

    private static GroupBox Section(string title, Control content)
    {
        var box = new GroupBox { Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10), MinimumSize = new Size(560, 0) };
        content.Dock = DockStyle.Fill;
        box.Controls.Add(content);
        return box;
    }

    private static TableLayoutPanel Rows(params (string Label, Control Value)[] rows)
    {
        var table = new TableLayoutPanel { ColumnCount = 2, AutoSize = true };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var (label, value) in rows)
        {
            table.Controls.Add(new Label { Text = label, AutoSize = true, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 16, 6) });
            table.Controls.Add(value);
        }
        return table;
    }

    private static FlowLayoutPanel Stack(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private static FlowLayoutPanel Line(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private sealed record DeviceItem(PairedDevice Device)
    {
        public override string ToString() => $"{Device.Name}   (paired {Device.PairedAt.LocalDateTime:d})";
    }
}
