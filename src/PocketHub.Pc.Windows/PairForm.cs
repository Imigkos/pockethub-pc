using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PocketHub.Pc.Windows;

/// <summary>The pairing dialog: shows the pairing code until a handheld pairs or it expires.</summary>
internal sealed class PairForm : Form
{
    private readonly Pairing _pairing;
    private readonly Label _expires;
    private readonly ThinBar _bar = new() { Size = new Size(320, 6), Margin = new Padding(0, 2, 0, 0) };
    private readonly System.Windows.Forms.Timer _timer;
    private readonly DateTimeOffset _expiresAt;

    public PairForm(Pairing pairing, int port)
    {
        _pairing = pairing;
        var code = pairing.StartCode();
        _expiresAt = DateTimeOffset.UtcNow + Pairing.CodeLifetime;

        Text = "Pair a handheld";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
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
            BackColor = Theme.Background,
        };
        layout.Controls.Add(Theme.Text("PAIR A HANDHELD", Theme.Caps, Theme.Secondary));
        layout.Controls.Add(Theme.Text("On the handheld, enter this code when PocketHub asks for it:"));
        layout.Controls.Add(new CodeTile(code));
        layout.Controls.Add(_bar);
        _expires = Theme.Text(font: Theme.Small, color: Theme.Muted);
        _expires.Margin = new Padding(0, 4, 0, 16);
        layout.Controls.Add(_expires);
        layout.Controls.Add(Theme.Text("ADDRESSES FOR THE HANDHELD", Theme.Caps, Theme.Secondary));
        var mono = new Font("Consolas", 10.5f);
        foreach (var (kind, address) in Addresses(port))
        {
            var label = Theme.Text(kind, Theme.Small, Theme.Muted);
            label.MinimumSize = new Size(120, 0);
            label.Margin = new Padding(0, 4, 0, 2);
            var value = Theme.Text(address, mono);
            value.Margin = new Padding(0, 2, 0, 2);
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), BackColor = Theme.Background };
            row.Controls.Add(label);
            row.Controls.Add(value);
            layout.Controls.Add(row);
        }
        var cancel = new PillButton("Cancel") { DialogResult = DialogResult.Cancel, Margin = new Padding(0, 18, 0, 0) };
        layout.Controls.Add(cancel);
        CancelButton = cancel;
        Controls.Add(layout);

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => UpdateCountdown();
        _timer.Start();
        UpdateCountdown();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Dispose();
        _pairing.Cancel();
        base.OnFormClosed(e);
    }

    private void UpdateCountdown()
    {
        var left = _expiresAt - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero || !_pairing.IsOpen)
        {
            Close();
            return;
        }
        _expires.Text = $"Code expires in {left:m\\:ss}";
        _bar.Value = (float)(left / Pairing.CodeLifetime);
    }

    /// <summary>LAN and Tailscale addresses this PC answers on, with where each one works.</summary>
    private static IEnumerable<(string Kind, string Address)> Addresses(int port)
    {
        var lines = new List<(string, string)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) continue;
                if (!NetworkPolicy.IsAllowed(address)) continue;
                var kind = nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) || address.GetAddressBytes() is [100, >= 64 and < 128, ..]
                    ? "Away (Tailscale)"
                    : "Home (LAN)";
                lines.Add((kind, $"{address}:{port}"));
            }
        }
        return lines.Count > 0 ? lines : [("Not found", "No LAN or Tailscale address")];
    }
}

/// <summary>The pairing code in large accent digits on a raised tile, like the handheld's code entry.</summary>
internal sealed class CodeTile : Control
{
    private static readonly Font CodeFont = new("Segoe UI Semibold", 34f);

    public CodeTile(string code)
    {
        Text = code;
        Size = new Size(320, 84);
        Margin = new Padding(0, 14, 0, 12);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Background);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Theme.Radius))
        using (var fill = new SolidBrush(Theme.Surface))
            g.FillPath(fill, path);
        // Each digit in its own slot, with a wider gap in the middle, so the code is easy to read across a room.
        var slot = 42;
        var gap = 18;
        var total = Text.Length * slot + gap;
        var x = (Width - total) / 2;
        for (var i = 0; i < Text.Length; i++)
        {
            if (i == Text.Length / 2) x += gap;
            TextRenderer.DrawText(g, Text[i].ToString(), CodeFont, new Rectangle(x, 0, slot, Height), Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            x += slot;
        }
    }
}
