namespace PocketHub.Pc.Windows;

/// <summary>
/// Asks for the user name and password of Apollo's web page. PocketHub signs in there to start a game before the
/// handheld's stream opens and to close a frozen game. The password is kept encrypted for this Windows user.
/// </summary>
internal sealed class ApolloLoginForm : Form
{
    private readonly AppController _app;
    private readonly TextBox _user = Theme.Input();
    private readonly TextBox _password = Theme.Input(secret: true);
    private readonly Label _message = Theme.Text(color: Theme.Muted);
    private readonly PillButton _save = new("Sign in and save", primary: true);

    public ApolloLoginForm(AppController app)
    {
        _app = app;
        Text = "Apollo web login";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(24);
        Font = Theme.Body;
        BackColor = Theme.Background;
        ForeColor = Theme.Foreground;

        var layout = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            AutoSize = true,
            WrapContents = false,
            Dock = DockStyle.Fill,
            MaximumSize = new Size(420, 0),
        };
        layout.Controls.Add(Theme.Text("APOLLO WEB LOGIN", Theme.Caps, Theme.Secondary));
        var intro = Theme.Text("The user name and password of Apollo's web page (https://localhost:47990). " +
            "With them, the handheld can start a game before its stream opens, and close a game that froze.");
        intro.MaximumSize = new Size(400, 0);
        layout.Controls.Add(intro);
        layout.Controls.Add(Theme.Text("User name", Theme.Small, Theme.Muted));
        layout.Controls.Add(_user);
        layout.Controls.Add(Theme.Text("Password", Theme.Small, Theme.Muted));
        layout.Controls.Add(_password);
        _message.MaximumSize = new Size(400, 0);
        _message.Margin = new Padding(0, 8, 0, 8);
        layout.Controls.Add(_message);

        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        buttons.Controls.Add(_save);
        if (app.Settings.Current.Apollo.HasWebLogin)
        {
            var forget = new PillButton("Forget");
            forget.Click += (_, _) => { _app.ForgetApolloLogin(); Close(); };
            buttons.Controls.Add(forget);
        }
        var cancel = new PillButton("Cancel") { DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        _user.Text = app.Settings.Current.Apollo.WebUser;
        _user.Width = _password.Width = 400;
        _message.Text = "Apollo keeps one web session at a time: if you sign in to its web page in a browser, PocketHub signs in again when it next needs to.";
        AcceptButton = _save;
        CancelButton = cancel;
        _save.Click += async (_, _) => await SaveAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);
    }

    private async Task SaveAsync()
    {
        _save.Enabled = false;
        _message.ForeColor = Theme.Muted;
        _message.Text = "Signing in to Apollo…";
        try
        {
            var error = await _app.SaveApolloLoginAsync(_user.Text, _password.Text);
            if (error is null)
            {
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            _message.ForeColor = Theme.Warning;
            _message.Text = error;
        }
        finally
        {
            if (!IsDisposed) _save.Enabled = true;
        }
    }
}
