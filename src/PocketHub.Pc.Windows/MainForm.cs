using System.Runtime.InteropServices;

namespace PocketHub.Pc.Windows;

/// <summary>
/// The app window, in PocketHub's Midnight look: a status stage across the top (what the PC is doing, with the game's
/// box art), then the settings in four panels. Minimizing or closing it hides it to the tray.
/// </summary>
internal sealed class MainForm : Form
{
    private const int ColumnWidth = 486;
    private const int Gutter = 14;

    private readonly AppController _app;
    private readonly System.Windows.Forms.Timer _refresh;
    private readonly Icon _mark = Theme.AppIcon(64);

    private readonly StatusStage _stage;
    private readonly PillButton _sleepNow = new("Sleep now");
    private readonly PillButton _keepAwake = new("Keep awake", primary: true) { Visible = false };

    private readonly FlowLayoutPanel _devices = Column();
    private readonly Segmented _idle = new(("Never", 0), ("10 min", 10), ("20 min", 20), ("30 min", 30), ("60 min", 60));
    private readonly Toggle _watchdog = new("Restart Apollo if it stops answering");
    private readonly Toggle _startup = new("Start with Windows, in the tray");
    private readonly Label _admin = Theme.Text(font: Theme.Small, color: Theme.Muted);
    private readonly PillButton _restartElevated = new("Restart as administrator") { Visible = false };
    private readonly StatusDot _apolloHookDot = new();
    private readonly Label _apolloHook = Theme.Text();
    private readonly StatusDot _apolloLoginDot = new();
    private readonly Label _apolloLogin = Theme.Text();
    private readonly PillButton _apolloLoginButton = new("Apollo web login");
    private readonly PillButton _connectApollo = new("Connect to Apollo", primary: true);
    private readonly Toggle _sol = new("Answer UpSnap's Sleep button (replaces SOL)");
    private readonly Label _solDetails = Theme.Text(font: Theme.Small, color: Theme.Muted);
    private readonly PillButton _copyPassword = new("Copy password");
    private readonly TextBox _bridgeUrl = Theme.Input();
    private readonly TextBox _readToken = Theme.Input(secret: true);
    private readonly Label _updateStatus = Theme.Text(color: Theme.Muted);
    private readonly PillButton _saveUpdate = new("Save and check");
    private readonly PillButton _installUpdate = new("Install update", primary: true) { Visible = false };
    private readonly FlowLayoutPanel _updateFields = Column();
    private readonly LinkLabel _editUpdates = Theme.Link("Change update settings");
    private readonly Panel _footer = new() { Height = 30, BackColor = Theme.Background, Margin = new Padding(0, 2, 0, 6) };
    private readonly Label _version = Theme.Text($"Version {PcApi.Version} on {Environment.MachineName}", Theme.Small, Theme.Faint);
    private Card? _handheldsCard;
    private bool _editingUpdates;

    private string? _artCover;
    private int _artRequest;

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
        Padding = new Padding(18, 14, 18, 4);
        AutoScaleMode = AutoScaleMode.Dpi;

        _stage = new StatusStage(_mark);
        _stage.Actions.Controls.Add(_sleepNow);
        _stage.Actions.Controls.Add(_keepAwake);
        _sleepNow.Margin = _keepAwake.Margin = new Padding(8, 0, 0, 0);
        _sleepNow.Click += (_, _) => _app.SleepNow();
        _keepAwake.Click += (_, _) => _app.KeepAwake();

        var left = Column();
        left.BackColor = Theme.Background;
        left.Margin = new Padding(0, 0, Gutter, 0);
        left.Controls.Add(_handheldsCard = new Card("Handhelds", HandheldContent()));
        left.Controls.Add(new Card("Updates", UpdateContent()));
        var right = Column();
        right.BackColor = Theme.Background;
        right.Controls.Add(new Card("Sleep", SleepContent()));
        right.Controls.Add(new Card("Apollo", ApolloContent()));
        _columns = [left, right];
        var columns = Row(left, right);
        columns.BackColor = Theme.Background;
        columns.Margin = new Padding(0);

        var page = Column();
        page.BackColor = Theme.Background;
        page.Controls.Add(_stage);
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
    /// Gives both columns one width, stretches the last card of the shorter column so both columns end on one line,
    /// and spans the stage and the footer across them.
    /// </summary>
    private void EqualizeCards()
    {
        var heights = new int[_columns.Length];
        var width = 0;
        var columnWidth = Math.Max(ColumnWidth, _columns.SelectMany(c => c.Controls.OfType<Card>()).Select(c => c.ContentWidth).DefaultIfEmpty(0).Max());
        for (var i = 0; i < _columns.Length; i++)
        {
            var cards = _columns[i].Controls.OfType<Card>().ToList();
            foreach (var card in cards) card.MinWidth = columnWidth;
            heights[i] = cards.Sum(c => c.NaturalHeight + c.Margin.Vertical);
            width += columnWidth + _columns[i].Margin.Horizontal;
        }
        var tallest = heights.Length == 0 ? 0 : heights.Max();
        for (var i = 0; i < _columns.Length; i++)
        {
            if (_columns[i].Controls.OfType<Card>().LastOrDefault() is { } last) last.ExtraHeight = tallest - heights[i];
        }
        if (_stage.Width != width) _stage.Width = width;
        if (_footer.Width != width)
        {
            _footer.Width = width;
            _version.Left = width - _version.Width;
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

    protected override void Dispose(bool disposing)
    {
        if (disposing) _mark.Dispose();
        base.Dispose(disposing);
    }

    private void HideToTray()
    {
        Hide();
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        HiddenToTrayFirstTime?.Invoke();
    }

    // ---------- Panels ----------

    private Control HandheldContent()
    {
        var content = Column();
        content.Controls.Add(_devices);
        var pair = new PillButton("Pair a handheld", primary: true) { Margin = new Padding(0, 10, 8, 0) };
        pair.Click += (_, _) => ShowPairing();
        content.Controls.Add(pair);
        return content;
    }

    private Control SleepContent()
    {
        var content = Column();
        content.Controls.Add(Theme.Text("After a stream ends, sleep the PC once nobody has used it for", color: Theme.Muted));
        content.Controls.Add(_idle);
        _idle.Chosen += minutes => _app.Settings.Update(s => s with
        {
            AutoSleep = minutes == 0
                ? s.AutoSleep with { Enabled = false }
                : new AutoSleepSettings { Enabled = true, IdleMinutes = minutes },
        });
        content.Controls.Add(Spacer(height: 4));
        content.Controls.Add(_sol);
        content.Controls.Add(Indented(_solDetails));
        content.Controls.Add(Indented(_copyPassword));
        _sol.CheckedChanged += (_, _) => Change(() => ShowError(_app.SetSolCompat(_sol.Checked)));
        _copyPassword.Click += (_, _) => Clipboard.SetText(_app.Settings.Current.SolCompat.Password);
        return content;
    }

    private Control ApolloContent()
    {
        var content = Column();
        content.Controls.Add(Row(_apolloHookDot, _apolloHook));
        content.Controls.Add(Indented(_connectApollo));
        content.Controls.Add(Row(_apolloLoginDot, _apolloLogin));
        content.Controls.Add(Indented(_apolloLoginButton));
        content.Controls.Add(Spacer(height: 6));
        content.Controls.Add(_watchdog);
        content.Controls.Add(_startup);
        content.Controls.Add(Indented(_admin, 54));
        content.Controls.Add(Indented(_restartElevated, 54));
        _apolloHook.MaximumSize = _apolloLogin.MaximumSize = new Size(420, 0);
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
        _updateFields.Margin = new Padding(0, 8, 0, 0);
        _updateFields.Controls.Add(Theme.Text("hserver bridge address", Theme.Small, Theme.Muted));
        _updateFields.Controls.Add(Theme.Field(_bridgeUrl));
        _updateFields.Controls.Add(Theme.Text("Read token (the one the handheld uses)", Theme.Small, Theme.Muted));
        _updateFields.Controls.Add(Theme.Field(_readToken));
        content.Controls.Add(_updateFields);
        var actions = Row(_saveUpdate, _installUpdate, _editUpdates);
        actions.Margin = new Padding(0, 6, 0, 0);
        _editUpdates.Anchor = AnchorStyles.Left;
        _editUpdates.Margin = new Padding(2, 3, 16, 3);
        content.Controls.Add(actions);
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
        // Once the bridge is set, the fields fold away behind a link, so the panel stays short.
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
        var links = Row(
            FooterLink("Open log", () => _app.OpenLog()),
            FooterLink("Apollo's web settings", () => OpenUrl("https://localhost:47990")),
            FooterLink("Export settings", OnExportSettings),
            FooterLink("Import settings", OnImportSettings));
        links.BackColor = Theme.Background;
        links.Location = new Point(2, 4);
        _version.Location = new Point(0, 7);
        _version.Margin = new Padding(0);
        _footer.Controls.Add(links);
        _footer.Controls.Add(_version);
        _version.SizeChanged += (_, _) => _version.Left = _footer.Width - _version.Width;
        return _footer;
    }

    private static LinkLabel FooterLink(string text, Action action)
    {
        var link = Theme.Link(text, Theme.Background);
        link.LinkColor = link.VisitedLinkColor = Theme.Muted;
        link.ActiveLinkColor = Theme.Foreground;
        link.Margin = new Padding(0, 3, 18, 3);
        link.LinkClicked += (_, _) => action();
        return link;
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


    // ---------- Refresh ----------

    private void RefreshAll()
    {
        _updating = true;
        SuspendLayout();
        try
        {
            var settings = _app.Settings.Current;
            _idle.Value = settings.AutoSleep.Enabled ? settings.AutoSleep.IdleMinutes : 0;

            _watchdog.Checked = settings.Apollo.WatchdogEnabled;
            _startup.Checked = _app.StartsWithWindows();
            _sol.Checked = settings.SolCompat.Enabled;
            _solDetails.Text = $"In UpSnap: Sleep-On-LAN port {settings.SolCompat.Port}, authorization on, user \"{settings.SolCompat.User}\"";
            _solDetails.Visible = _copyPassword.Visible = settings.SolCompat.Enabled;

            _devices.Controls.Clear();
            if (_handheldsCard is not null)
                _handheldsCard.Badge = settings.Devices.Count switch { 0 => "", 1 => "1 paired", var n => $"{n} paired" };
            if (settings.Devices.Count == 0)
                _devices.Controls.Add(Theme.Text("No handheld yet. Pair one to sleep, wake and launch games on this PC from it.", color: Theme.Muted));
            foreach (var device in settings.Devices)
                _devices.Controls.Add(DeviceRow(device));

            if (!_bridgeUrl.Focused) _bridgeUrl.Text = settings.Update.BridgeUrl;
            if (!_readToken.Focused) _readToken.Text = settings.Update.ReadToken;
            RefreshUpdates();

            var hooked = _app.HooksInstalled();
            _apolloHook.Text = hooked ? "Apollo tells PocketHub when streams start and end." : "Apollo isn't connected yet, so streams go unnoticed.";
            _apolloHookDot.DotColor = hooked ? Theme.Secondary : Theme.Warning;
            _connectApollo.Parent!.Visible = !hooked;
            var login = settings.Apollo.HasWebLogin;
            _apolloLogin.Text = login
                ? $"The handheld can start and force close games (Apollo login \"{settings.Apollo.WebUser}\")."
                : "Save Apollo's web login so the handheld can start and force close games.";
            _apolloLoginDot.DotColor = login ? Theme.Secondary : Theme.Raised;
            _apolloLoginButton.Text = login ? "Change web login" : "Apollo web login";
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
        var remove = new PillButton("Remove", quiet: true) { Margin = new Padding(0, 4, 0, 0) };
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"Remove {device.Name}? It will need to pair again.", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                _app.Pairing.Revoke(device.Id);
        };
        var name = Theme.Text(device.Name, Theme.Strong);
        name.Margin = new Padding(0, 0, 0, 0);
        name.AutoEllipsis = true;
        name.MaximumSize = new Size(270, 0);
        var when = Theme.Text($"Paired {device.PairedAt.LocalDateTime:d MMM yyyy}", Theme.Small, Theme.Muted);
        when.Margin = new Padding(0, 0, 0, 0);
        var text = Column();
        text.Controls.Add(name);
        text.Controls.Add(when);
        text.MinimumSize = new Size(290, 0);
        var row = Row(new HandheldGlyph(), text, remove);
        row.Margin = new Padding(0, 2, 0, 6);
        return row;
    }

    private void RefreshStatus()
    {
        if (!Visible) return;
        var watchdog = _app.Supervisor?.Watchdog.Status;
        var stream = _app.Supervisor?.Stream.Snapshot;
        var sleepAt = _app.Supervisor?.IdleSleep.SleepAt;
        var handhelds = _app.Settings.Current.Devices.Count;

        if (_app.Supervisor is null)
            _stage.SetState("PocketHub can't listen", _app.HostError ?? "The handheld can't reach this PC.", Theme.Warning, false);
        else if (stream?.Active == true)
        {
            var game = stream.Game?.Name;
            var to = stream.Client is { } client && client != StreamTracker.WebLaunchClient ? $"to {client} " : "";
            var since = stream.Since is { } start ? $"for {Duration(DateTimeOffset.UtcNow - start)}" : "";
            _stage.SetState(game is null ? "Streaming" : $"Streaming {game}", $"Streaming {to}{since}".Trim() + ".", Theme.Accent, true);
        }
        else if (stream?.Game is { } paused)
            _stage.SetState($"{paused.Name} is paused", "Nobody is watching. Resume it from the handheld, or force close it there.", Theme.Accent, false);
        else if (watchdog?.ApolloReady == true)
            _stage.SetState("Ready to stream", ReadyDetail(watchdog.ServerInfo?.AppVersion, handhelds), Theme.Secondary, false);
        else if (watchdog?.Health == WatchdogHealth.Missing)
            _stage.SetState("Apollo isn't installed", "Install Apollo on this PC, then PocketHub picks it up on its own.", Theme.Warning, false);
        else if (watchdog?.Health == WatchdogHealth.Recovering)
            _stage.SetState("Restarting Apollo", "Apollo stopped answering, so PocketHub is starting it again.", Theme.Accent, false);
        else
            _stage.SetState("Apollo isn't answering", "Apollo: " + _app.ApolloText(), Theme.Warning, false);

        _stage.SetSleep(sleepAt is not null ? _app.AutoSleepText()
            : _app.Settings.Current.AutoSleep.Enabled ? $"Sleeps {_app.AutoSleepText()}" : "Auto-sleep is off", sleepAt is not null);
        _keepAwake.Visible = sleepAt is not null;
        _sleepNow.Visible = _app.Supervisor is not null;
        RefreshArt(stream);

        var elevated = WindowsSetup.IsElevated;
        _admin.Text = elevated ? "Running as administrator." : "Not running as administrator, so Apollo can't be restarted.";
        _admin.Parent!.Visible = _startup.Checked || !elevated;
        _restartElevated.Visible = !elevated && _startup.Checked;
        EqualizeCards();
    }

    private static string ReadyDetail(string? apolloVersion, int handhelds)
    {
        var apollo = apolloVersion is { Length: > 0 } ? $"Apollo {apolloVersion} is answering" : "Apollo is answering";
        return handhelds switch
        {
            0 => $"{apollo}. Pair a handheld to start streaming from it.",
            1 => $"{apollo}. Your handheld can wake, launch and stream.",
            _ => $"{apollo}. {handhelds} handhelds can wake, launch and stream.",
        };
    }

    private static string Duration(TimeSpan span) => span.TotalMinutes < 1 ? "under a minute"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min"
        : $"{(int)span.TotalHours} h {span.Minutes} min";

    /// <summary>Shows the box art of the game on the PC, from the library the handhelds browse, read off the UI thread.</summary>
    private void RefreshArt(StreamSnapshot? stream)
    {
        var library = _app.Library;
        var cover = stream?.Game is { } game && library is not null ? FindGame(library.Current, game)?.Cover : null;
        if (cover == _artCover) return;
        _artCover = cover;
        var request = ++_artRequest;
        if (cover is null || library is null)
        {
            _stage.Art = null;
            return;
        }
        _ = LoadArtAsync(library, cover, request);
    }

    private static LibraryGame? FindGame(LibrarySnapshot library, StreamGame game) =>
        (game.Uuid is { } uuid ? library.Games.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase)) : null)
        ?? library.Games.FirstOrDefault(g => string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase));

    private async Task LoadArtAsync(AppLibrary library, string cover, int request)
    {
        Image? art = null;
        try
        {
            art = await Task.Run(async () =>
                await library.ReadCoverAsync(cover, CancellationToken.None) is { } image ? Decode(image.Bytes) : null);
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException or IOException)
        {
            // WebP or a broken file: keep the PocketHub mark.
        }
        if (IsDisposed || request != _artRequest)
        {
            art?.Dispose();
            return;
        }
        _stage.Art = art;
    }

    /// <summary>Decodes box art to a small bitmap, so the window holds a few hundred KB at most.</summary>
    private static Bitmap Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var image = Image.FromStream(stream);
        var scale = Math.Min(1f, 256f / image.Height);
        var small = new Bitmap(Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale)));
        using var g = Graphics.FromImage(small);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(image, 0, 0, small.Width, small.Height);
        return small;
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
        BackColor = Theme.Panel,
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
            BackColor = Theme.Panel,
        };
        foreach (var control in controls)
        {
            if (control is Label label) label.Anchor = AnchorStyles.Left;
            row.Controls.Add(control);
        }
        return row;
    }

    /// <summary>A row that lines [control] up with the text after a dot (22) or a toggle (54).</summary>
    private static FlowLayoutPanel Indented(Control control, int indent = 22) => Row(Spacer(indent), control);

    private static Control Spacer(int width = 0, int height = 0) => new Panel
    {
        Size = new Size(Math.Max(width, 1), Math.Max(height, 1)),
        Margin = new Padding(0),
        BackColor = Theme.Panel,
    };
}
