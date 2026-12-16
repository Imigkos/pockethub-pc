namespace PocketHub.Pc.Windows;

/// <summary>The app window, in PocketHub's Midnight look. Minimizing or closing it hides it to the tray.</summary>
internal sealed class MainForm : Form
{
    private static readonly int[] IdleChoices = [10, 20, 30, 60];

    private readonly AppController _app;
    private readonly System.Windows.Forms.Timer _refresh;

    private readonly StatusDot _apolloDot = new();
    private readonly Label _apollo = Theme.Text();
    private readonly StatusDot _streamDot = new();
    private readonly Label _stream = Theme.Text();
    private readonly Label _autoSleep = Theme.Text(color: Theme.Muted);
    private readonly PillButton _keepAwake = new("Keep awake", primary: true) { Visible = false };

    private readonly FlowLayoutPanel _devices = Column();
    private readonly List<PillButton> _idleButtons = [];
    private readonly Toggle _watchdog = new("Restart Apollo if it stops answering");
    private readonly Toggle _startup = new("Start with Windows, in the tray");
    private readonly Label _admin = Theme.Text(font: Theme.Small, color: Theme.Muted);
    private readonly PillButton _restartElevated = new("Restart as administrator") { Visible = false };
    private readonly Label _apolloHook = Theme.Text();
    private readonly Label _apolloLogin = Theme.Text();
    private readonly PillButton _apolloLoginButton = new("Apollo web login");
    private readonly PillButton _connectApollo = new("Connect to Apollo", primary: true);
    private readonly Toggle _sol = new("Answer UpSnap's Sleep button (replaces SOL)");
    private readonly Label _solDetails = Theme.Text(font: Theme.Small, color: Theme.Muted);
    private readonly PillButton _copyPassword = new("Copy password");
    private readonly TextBox _bridgeUrl = Theme.Input();
    private readonly TextBox _readToken = Theme.Input(secret: true);
    private readonly Label _updateStatus = Theme.Text(font: Theme.Small, color: Theme.Muted);
    private readonly PillButton _saveUpdate = new("Save and check");
    private readonly PillButton _installUpdate = new("Install update", primary: true) { Visible = false };
    private readonly FlowLayoutPanel _updateFields = Column();
    private readonly LinkLabel _editUpdates = Theme.Link("Change update settings");
    private readonly StatusChip _chip = new();
    private readonly Panel _header = new() { Height = 64, BackColor = Theme.Background, Margin = new Padding(0, 0, 0, 14) };
    private Card? _handheldsCard;
    private bool _editingUpdates;

    private FlowLayoutPanel[] _columns = [];
    private bool _updating;
    private bool _quitting;
    private bool _toldAboutTray;

    public MainForm(AppController app, Icon icon)
    {
        _app = app;
        Text = "PocketHub PC";
        Icon = icon;
        BackColor = Theme.Background;
        ForeColor = Theme.Foreground;
        Font = Theme.Body;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20, 16, 20, 8);
        AutoScaleMode = AutoScaleMode.Dpi;

        var left = Column();
        left.BackColor = Theme.Background;
        left.Margin = new Padding(0, 0, 12, 0);
        left.Controls.Add(new Card("Now", StatusContent()));
        left.Controls.Add(_handheldsCard = new Card("Handhelds", HandheldContent()));
        left.Controls.Add(new Card("Updates", UpdateContent()));
        var right = Column();
        right.BackColor = Theme.Background;
        right.Controls.Add(new Card("Power", PowerContent()));
        right.Controls.Add(new Card("Apollo and startup", SetupContent()));
        _columns = [left, right];
        var columns = Row(left, right);
        columns.BackColor = Theme.Background;

        var page = Column();
        page.BackColor = Theme.Background;
        page.Controls.Add(Header());
        page.Controls.Add(columns);
        page.Controls.Add(Footer());
        Controls.Add(page);
        _app.UpdateChanged += () =>
        {
            RefreshUpdates();
            EqualizeCards();
        };

        _app.Settings.Changed += _ => BeginInvokeIfReady(RefreshAll);
        _refresh = new System.Windows.Forms.Timer { Interval = 2000 };
        _refresh.Tick += (_, _) => RefreshStatus();
        RefreshAll();
    }

    public event Action? HiddenToTrayFirstTime;

    /// <summary>Lets Quit in the tray really close the window.</summary>
    public void PrepareToQuit() => _quitting = true;

    public void ShowFromTray()
    {
        Show();
        RefreshAll();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);
    }

    /// <summary>
    /// Gives the cards in each column the width of the widest one, stretches the last card of the shorter column so
    /// both columns end on one line, and spreads the header across the top.
    /// </summary>
    private void EqualizeCards()
    {
        var width = 0;
        var heights = new int[_columns.Length];
        for (var i = 0; i < _columns.Length; i++)
        {
            var cards = _columns[i].Controls.OfType<Card>().ToList();
            if (cards.Count == 0) continue;
            var columnWidth = Math.Max(470, cards.Max(c => c.ContentWidth));
            foreach (var card in cards) card.MinWidth = columnWidth;
            heights[i] = cards.Sum(c => c.NaturalHeight + c.Margin.Vertical);
            width += columnWidth + _columns[i].Margin.Horizontal;
        }
        var tallest = heights.Length == 0 ? 0 : heights.Max();
        for (var i = 0; i < _columns.Length; i++)
        {
            if (_columns[i].Controls.OfType<Card>().LastOrDefault() is { } last) last.ExtraHeight = tallest - heights[i];
        }
        if (_header.Width != width)
        {
            _header.Width = width;
            _chip.Left = width - _chip.Width;
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // Nothing polls while the window is in the tray.
        _refresh.Enabled = Visible;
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

    private void HideToTray()
    {
        Hide();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        HiddenToTrayFirstTime?.Invoke();
    }

    // ---------- Sections ----------

    private Control Header()
    {
        var title = Theme.Text("PocketHub PC", Theme.Title);
        title.Location = new Point(0, 0);
        var subtitle = Theme.Text($"{Environment.MachineName}  ·  version {PcApi.Version}", Theme.Small, Theme.Muted);
        subtitle.Location = new Point(2, 38);
        _chip.Top = 10;
        _chip.SizeChanged += (_, _) => _chip.Left = _header.Width - _chip.Width;
        _header.Controls.Add(title);
        _header.Controls.Add(subtitle);
        _header.Controls.Add(_chip);
        return _header;
    }

    private Control StatusContent()
    {
        var content = Column();
        content.Controls.Add(Row(_apolloDot, _apollo));
        content.Controls.Add(Row(_streamDot, _stream));
        content.Controls.Add(Row(Spacer(20), _autoSleep, _keepAwake));
        _keepAwake.Click += (_, _) => _app.KeepAwake();
        return content;
    }

    private Control HandheldContent()
    {
        var content = Column();
        content.Controls.Add(_devices);
        var pair = new PillButton("Pair a handheld", primary: true);
        pair.Click += (_, _) => ShowPairing();
        content.Controls.Add(pair);
        return content;
    }

    private Control PowerContent()
    {
        var content = Column();
        content.Controls.Add(Theme.Text("Sleep the PC after a stream ends and nobody uses it for", color: Theme.Muted));
        var choices = Row();
        AddIdleChoice(choices, "Never", 0);
        foreach (var minutes in IdleChoices) AddIdleChoice(choices, $"{minutes} min", minutes);
        content.Controls.Add(choices);
        content.Controls.Add(Spacer(height: 6));
        content.Controls.Add(_sol);
        content.Controls.Add(Row(Spacer(50), _solDetails));
        content.Controls.Add(Row(Spacer(50), _copyPassword));
        _sol.CheckedChanged += (_, _) => Change(() => ShowError(_app.SetSolCompat(_sol.Checked)));
        _copyPassword.Click += (_, _) => Clipboard.SetText(_app.Settings.Current.SolCompat.Password);
        var sleep = new PillButton("Sleep now");
        sleep.Click += (_, _) => _app.SleepNow();
        content.Controls.Add(sleep);
        return content;
    }

    private Control SetupContent()
    {
        var content = Column();
        content.Controls.Add(_apolloHook);
        content.Controls.Add(_connectApollo);
        content.Controls.Add(_apolloLogin);
        content.Controls.Add(_apolloLoginButton);
        content.Controls.Add(_watchdog);
        content.Controls.Add(_startup);
        content.Controls.Add(Row(Spacer(50), _admin));
        content.Controls.Add(Row(Spacer(50), _restartElevated));
        _connectApollo.Click += (_, _) => OnConnectApollo();
        _apolloLoginButton.Click += (_, _) =>
        {
            using var dialog = new ApolloLoginForm(_app);
            dialog.ShowDialog(this);
            RefreshAll();
        };
        _watchdog.CheckedChanged += (_, _) => Change(() =>
            _app.Settings.Update(s => s with { Apollo = s.Apollo with { WatchdogEnabled = _watchdog.Checked } }));
        _startup.CheckedChanged += (_, _) => Change(OnStartupChanged);
        _restartElevated.Click += (_, _) => OnRestartElevated();
        return content;
    }

    private Control UpdateContent()
    {
        var content = Column();
        content.Controls.Add(_updateStatus);
        _updateFields.Margin = new Padding(0, 6, 0, 0);
        _updateFields.Controls.Add(Theme.Text("hserver bridge address", Theme.Small, Theme.Muted));
        _updateFields.Controls.Add(Theme.Field(_bridgeUrl));
        _updateFields.Controls.Add(Theme.Text("Read token (the one the handheld uses)", Theme.Small, Theme.Muted));
        _updateFields.Controls.Add(Theme.Field(_readToken));
        content.Controls.Add(_updateFields);
        content.Controls.Add(Row(_saveUpdate, _installUpdate, _editUpdates));
        _updateStatus.Margin = new Padding(0, 0, 0, 4);
        _bridgeUrl.PlaceholderText = "http://100.96.25.125:8092";
        _editUpdates.LinkClicked += (_, _) =>
        {
            _editingUpdates = !_editingUpdates;
            RefreshAll();
            if (_editingUpdates) _bridgeUrl.Focus();
        };
        _saveUpdate.Click += async (_, _) =>
        {
            _saveUpdate.Enabled = false;
            try
            {
                var error = await _app.SaveUpdateSettingsAsync(_bridgeUrl.Text, _readToken.Text);
                if (!ShowError(error) && _app.Settings.Current.Update.BridgeUrl.Length > 0)
                {
                    _editingUpdates = false;
                    RefreshAll();
                }
            }
            finally
            {
                _saveUpdate.Enabled = true;
            }
        };
        _installUpdate.Click += async (_, _) =>
        {
            _installUpdate.Enabled = false;
            if (await _app.InstallUpdateAsync())
            {
                PrepareToQuit();
                Application.Exit();
                return;
            }
            _installUpdate.Enabled = true;
        };
        return content;
    }

    private void RefreshUpdates()
    {
        if (IsDisposed) return;
        var configured = _app.Settings.Current.Update.BridgeUrl.Length > 0;
        _updateStatus.Text = _app.UpdateStatus.Length > 0 ? _app.UpdateStatus
            : configured ? "Checks for updates twice a day through hserver."
            : "Add hserver's bridge address to get updates.";
        // Once the bridge is set, the fields fold away behind a link, so the card stays short.
        var showFields = !configured || _editingUpdates;
        _updateFields.Visible = _saveUpdate.Visible = showFields;
        _editUpdates.Visible = configured;
        _editUpdates.Text = _editingUpdates ? "Cancel" : "Change update settings";
        _installUpdate.Visible = _app.AvailableUpdate is not null;
        _installUpdate.Text = _app.AvailableUpdate is { } update ? $"Install {update.Version}" : "Install update";
        _saveUpdate.Enabled = _installUpdate.Enabled = !_app.UpdateBusy;
    }

    private Control Footer()
    {
        var log = Theme.Link("Open log", Theme.Background);
        log.LinkColor = log.VisitedLinkColor = Theme.Muted;
        log.LinkClicked += (_, _) => _app.OpenLog();
        var apollo = Theme.Link("Apollo's web settings", Theme.Background);
        apollo.LinkColor = apollo.VisitedLinkColor = Theme.Muted;
        apollo.LinkClicked += (_, _) => OpenUrl("https://localhost:47990");
        var port = Theme.Text($"Handhelds reach this PC on port {_app.Settings.Current.Port}", Theme.Small, Theme.Muted);
        port.Margin = new Padding(0, 3, 0, 3);
        var export = Theme.Link("Export settings", Theme.Background);
        export.LinkColor = export.VisitedLinkColor = Theme.Muted;
        export.LinkClicked += (_, _) => OnExportSettings();
        var import = Theme.Link("Import settings", Theme.Background);
        import.LinkColor = import.VisitedLinkColor = Theme.Muted;
        import.LinkClicked += (_, _) => OnImportSettings();
        var footer = Row(log, apollo, export, import, port);
        footer.BackColor = Theme.Background;
        footer.Margin = new Padding(0, 0, 0, 8);
        return footer;
    }

    /// <summary>Saves every setting, paired handhelds included, to a JSON file the user picks.</summary>
    private void OnExportSettings()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Export PocketHub PC settings",
            Filter = "PocketHub PC settings (*.json)|*.json",
            FileName = $"pockethub-pc-settings-{DateTime.Now:yyyy-MM-dd}.json",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dialog.FileName, _app.Settings.Export());
            _app.Log.Info($"Exported settings to {dialog.FileName}");
            MessageBox.Show(this,
                "Settings exported.\n\nThe file holds the hserver read token and the pairing of your handhelds, so keep it private. " +
                "Apollo's web password only works on this PC and Windows account.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowError($"Couldn't save the file: {e.Message}");
        }
    }

    /// <summary>Replaces every setting with a backup's, after asking.</summary>
    private void OnImportSettings()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Import PocketHub PC settings",
            Filter = "PocketHub PC settings (*.json)|*.json|All files (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        PcSettings backup;
        try
        {
            backup = SettingsStore.ParseBackup(File.ReadAllText(dialog.FileName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowError(e.Message);
            return;
        }
        var handhelds = backup.Devices.Count == 1 ? "1 paired handheld" : $"{backup.Devices.Count} paired handhelds";
        if (MessageBox.Show(this, $"Replace all settings with this backup ({handhelds})? The current settings are overwritten.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _app.Settings.Restore(backup);
        _app.Log.Info($"Imported settings from {dialog.FileName}");
        _editingUpdates = false;
        RefreshAll();
    }

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No browser registered; nothing useful to do.
        }
    }

    private void AddIdleChoice(FlowLayoutPanel row, string text, int minutes)
    {
        var button = new PillButton(text) { Tag = minutes };
        button.Click += (_, _) => _app.Settings.Update(s => s with
        {
            AutoSleep = minutes == 0
                ? s.AutoSleep with { Enabled = false }
                : new AutoSleepSettings { Enabled = true, IdleMinutes = minutes },
        });
        _idleButtons.Add(button);
        row.Controls.Add(button);
    }

    // ---------- Refresh ----------

    private void RefreshAll()
    {
        _updating = true;
        SuspendLayout();
        try
        {
            var settings = _app.Settings.Current;
            var selected = settings.AutoSleep.Enabled ? settings.AutoSleep.IdleMinutes : 0;
            foreach (var button in _idleButtons) button.Selected = (int)button.Tag! == selected;

            _watchdog.Checked = settings.Apollo.WatchdogEnabled;
            _startup.Checked = _app.StartsWithWindows();
            _sol.Checked = settings.SolCompat.Enabled;
            _solDetails.Text = $"In UpSnap: Sleep-On-LAN port {settings.SolCompat.Port}, authorization on, user \"{settings.SolCompat.User}\"";
            _solDetails.Visible = _copyPassword.Visible = settings.SolCompat.Enabled;

            _devices.Controls.Clear();
            if (_handheldsCard is not null) _handheldsCard.Badge = settings.Devices.Count > 0 ? $"{settings.Devices.Count} PAIRED" : "";
            if (settings.Devices.Count == 0)
                _devices.Controls.Add(Theme.Text("No handheld paired yet.", color: Theme.Muted));
            foreach (var device in settings.Devices)
                _devices.Controls.Add(DeviceRow(device));

            if (!_bridgeUrl.Focused) _bridgeUrl.Text = settings.Update.BridgeUrl;
            if (!_readToken.Focused) _readToken.Text = settings.Update.ReadToken;
            RefreshUpdates();

            var hooked = _app.HooksInstalled();
            _apolloHook.Text = hooked ? "Apollo tells PocketHub when streams start and end." : "Apollo isn't connected yet.";
            _apolloHook.ForeColor = hooked ? Theme.Foreground : Theme.Warning;
            _connectApollo.Visible = !hooked;
            var login = settings.Apollo.HasWebLogin;
            _apolloLogin.Text = login
                ? $"The handheld can start and force close games (Apollo login \"{settings.Apollo.WebUser}\")."
                : "Save Apollo's web login so the handheld can start and force close games.";
            _apolloLogin.ForeColor = login ? Theme.Foreground : Theme.Muted;
        }
        finally
        {
            ResumeLayout();
            _updating = false;
        }
        RefreshStatus();
        EqualizeCards();
    }

    private Control DeviceRow(PairedDevice device)
    {
        var remove = new PillButton("Remove");
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"Remove {device.Name}? It will need to pair again.", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                _app.Pairing.Revoke(device.Id);
        };
        var name = Theme.Text(device.Name, Theme.Strong);
        name.MinimumSize = new Size(150, 0);
        name.MaximumSize = new Size(150, 0);
        name.AutoEllipsis = true;
        var when = Theme.Text($"Paired {device.PairedAt.LocalDateTime:d}", Theme.Small, Theme.Muted);
        when.MinimumSize = new Size(170, 0);
        return Row(new StatusDot { DotColor = Theme.Secondary }, name, when, remove);
    }

    private void RefreshStatus()
    {
        if (!Visible) return;
        var watchdog = _app.Supervisor?.Watchdog.Status;
        _apollo.Text = "Apollo: " + _app.ApolloText();
        _apolloDot.DotColor = watchdog switch
        {
            null => Theme.Warning,
            { ApolloReady: true } => Theme.Secondary,
            { Health: WatchdogHealth.Recovering or WatchdogHealth.Waiting } => Theme.Accent,
            _ => Theme.Warning,
        };
        var stream = _app.Supervisor?.Stream.Snapshot;
        _stream.Text = _app.StreamText();
        _streamDot.DotColor = stream?.Active == true ? Theme.Accent : Theme.Raised;
        var sleepSoon = _app.Supervisor?.IdleSleep.SleepAt is not null;
        _autoSleep.Text = "Auto-sleep: " + _app.AutoSleepText();
        _autoSleep.ForeColor = sleepSoon ? Theme.Warning : Theme.Muted;
        _keepAwake.Visible = sleepSoon;

        if (_app.Supervisor is null) _chip.SetStatus("Not listening", Theme.Warning);
        else if (stream?.Active == true) _chip.SetStatus("Streaming", Theme.Accent);
        else if (sleepSoon) _chip.SetStatus("Sleeping soon", Theme.Warning);
        else if (watchdog?.ApolloReady == true) _chip.SetStatus("Ready to stream", Theme.Secondary);
        else _chip.SetStatus("Apollo offline", Theme.Warning);

        var elevated = WindowsSetup.IsElevated;
        _admin.Text = elevated ? "Running as administrator." : "Not running as administrator, so Apollo can't be restarted.";
        _admin.Visible = _startup.Checked || !elevated;
        _restartElevated.Visible = !elevated && _startup.Checked;
        EqualizeCards();
    }

    // ---------- Actions ----------

    private void ShowPairing()
    {
        using var form = new PairForm(_app.Pairing, _app.Settings.Current.Port);
        form.ShowDialog(this);
        RefreshAll();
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

    private static FlowLayoutPanel Column() => new()
    {
        FlowDirection = FlowDirection.TopDown,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        WrapContents = false,
        Margin = new Padding(0),
        BackColor = Theme.Surface,
    };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0, 2, 0, 2),
            BackColor = Theme.Surface,
        };
        foreach (var control in controls)
        {
            if (control is Label label) label.Anchor = AnchorStyles.Left;
            row.Controls.Add(control);
        }
        return row;
    }

    private static Control Spacer(int width = 0, int height = 0) => new Panel
    {
        Size = new Size(Math.Max(width, 1), Math.Max(height, 1)),
        Margin = new Padding(0),
        BackColor = Theme.Surface,
    };
}
