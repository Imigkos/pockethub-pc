using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PocketHub.Pc.Windows;

/// <summary>The only window the app opens: shows the pairing code until a handheld pairs or it expires.</summary>
internal sealed class PairForm : Form
{
    private readonly Pairing _pairing;
    private readonly Label _expires;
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
        };
        layout.Controls.Add(Theme.Text("PAIR A HANDHELD", Theme.Caps, Theme.Secondary));
        layout.Controls.Add(Theme.Text("On the handheld, enter this code when PocketHub asks for it:"));
        layout.Controls.Add(new Label
        {
            Text = $"{code[..3]} {code[3..]}",
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", 40f),
            ForeColor = Theme.Accent,
            Margin = new Padding(0, 12, 0, 12),
        });
        layout.Controls.Add(Theme.Text("PC addresses for the handheld:", color: Theme.Muted));
        foreach (var line in AddressLines(port))
            layout.Controls.Add(Theme.Text(line, new Font("Consolas", 10f)));
        _expires = Theme.Text(color: Theme.Muted);
        _expires.Margin = new Padding(0, 12, 0, 12);
        layout.Controls.Add(_expires);
        var cancel = new PillButton("Cancel") { DialogResult = DialogResult.Cancel };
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
    }

    /// <summary>LAN and Tailscale addresses this PC answers on.</summary>
    private static IEnumerable<string> AddressLines(int port)
    {
        var lines = new List<string>();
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
                lines.Add($"{kind,-17} {address}:{port}");
            }
        }
        return lines.Count > 0 ? lines : ["No LAN or Tailscale address found"];
    }
}
