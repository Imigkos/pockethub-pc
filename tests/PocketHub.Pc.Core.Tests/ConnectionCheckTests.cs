using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

namespace PocketHub.Pc.Tests;

internal sealed class FakeTailscale(string? status) : ITailscale
{
    public int Reads;
    public Task<string?> StatusJsonAsync(CancellationToken cancellationToken)
    {
        Reads++;
        return Task.FromResult(status);
    }
}

public sealed class ConnectionCheckTests
{
    private static readonly IPAddress Handheld = IPAddress.Parse("100.101.102.103");

    private static string Status(string curAddr = "", string peerRelay = "", string relay = "fra", bool active = true) => JsonSerializer.Serialize(new
    {
        BackendState = "Running",
        Peer = new Dictionary<string, object>
        {
            ["nodekey:other"] = new { TailscaleIPs = new[] { "100.96.25.125" }, CurAddr = "192.168.1.104:41641", Relay = "ams", PeerRelay = "", Active = true },
            ["nodekey:handheld"] = new { TailscaleIPs = new[] { "100.101.102.103", "fd7a:115c:a1e0::9" }, CurAddr = curAddr, Relay = relay, PeerRelay = peerRelay, Active = active },
        },
    });

    [Fact]
    public void Reads_the_path_of_the_right_peer()
    {
        Assert.Equal((ConnectionPath.TailscaleDirect, null), ConnectionCheck.PathTo(Handheld, Status(curAddr: "203.0.113.7:41641")));
        Assert.Equal((ConnectionPath.TailscaleRelay, "fra"), ConnectionCheck.PathTo(Handheld, Status()));
        Assert.Equal((ConnectionPath.TailscalePeerRelay, null), ConnectionCheck.PathTo(Handheld, Status(peerRelay: "203.0.113.7:7777:vni:1")));
        Assert.Equal((ConnectionPath.TailscaleRelay, "fra"), ConnectionCheck.PathTo(IPAddress.Parse("fd7a:115c:a1e0::9"), Status()));
    }

    [Fact]
    public void Says_unknown_instead_of_guessing()
    {
        // An idle peer has no current address either; that doesn't make it relayed.
        Assert.Equal(ConnectionPath.TailscaleUnknown, ConnectionCheck.PathTo(Handheld, Status(active: false)).Path);
        Assert.Equal(ConnectionPath.TailscaleUnknown, ConnectionCheck.PathTo(IPAddress.Parse("100.64.0.1"), Status()).Path);
        foreach (var odd in new[] { "", "not json", "[]", "{}", """{"Peer":null}""", """{"Peer":{"a":null,"b":{"TailscaleIPs":null}}}""" })
            Assert.Equal(ConnectionPath.TailscaleUnknown, ConnectionCheck.PathTo(Handheld, odd).Path);
    }

    [Fact]
    public async Task Lan_callers_never_ask_tailscale()
    {
        var tailscale = new FakeTailscale(Status());
        var lan = await ConnectionCheck.ReadAsync(IPAddress.Parse("::ffff:192.168.1.50"), tailscale, default);
        Assert.Equal(new ConnectionResponse(1, ConnectionPath.Lan, "192.168.1.50", null), lan);
        Assert.Equal(0, tailscale.Reads);

        var away = await ConnectionCheck.ReadAsync(IPAddress.Parse("::ffff:100.101.102.103"), tailscale, default);
        Assert.Equal(new ConnectionResponse(1, ConnectionPath.TailscaleRelay, "100.101.102.103", "fra"), away);
        Assert.Equal(ConnectionPath.TailscaleUnknown, (await ConnectionCheck.ReadAsync(Handheld, new FakeTailscale(null), default)).Path);
        Assert.Equal(ConnectionPath.TailscaleUnknown, (await ConnectionCheck.ReadAsync(Handheld, null, default)).Path);
    }

    [Fact]
    public async Task Cli_reads_output_and_gives_up_on_a_missing_failing_or_hung_program()
    {
        Assert.Null(await new TailscaleCli("/no/such/tailscale").StatusJsonAsync(default));
        if (OperatingSystem.IsWindows()) return; // The rest uses shell scripts as stand-ins.
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string Script(string name, string body)
            {
                var path = Path.Combine(dir, name);
                File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return path;
            }
            Assert.Equal("status --json\n", await new TailscaleCli(Script("ok", "echo \"$@\"")).StatusJsonAsync(default));
            Assert.Null(await new TailscaleCli(Script("fails", "echo '{}'; exit 1")).StatusJsonAsync(default));
            Assert.Null(await new TailscaleCli(Script("hangs", "exec sleep 30"), TimeSpan.FromMilliseconds(200)).StatusJsonAsync(default));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Routes_need_pairing_and_send_exactly_the_asked_size()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var settings = new SettingsStore(Path.Combine(dir, "settings.json"));
        var pairing = new Pairing(settings, TimeProvider.System);
        var apollo = new FakeApollo();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using WebApplication app = PcApi.Build(settings, pairing,
            new PcPlatform(apollo, apollo, new FakePower(), new FakeActivity(), TimeProvider.System), IPAddress.Loopback, portOverride: port, runChecks: false);
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/speedtest?mb=1")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/v1/connection")).StatusCode);

            var token = pairing.TryPair(pairing.StartCode(), "Pocket Max").Token!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            foreach (var bad in new[] { "0", "65", "x" })
                Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"/v1/speedtest?mb={bad}")).StatusCode);
            Assert.Equal(2 * 1048576, (await http.GetByteArrayAsync("/v1/speedtest?mb=2")).Length);

            // A handheld that stops reading early doesn't break the next request.
            using (var partial = await http.GetAsync("/v1/speedtest?mb=64", HttpCompletionOption.ResponseHeadersRead))
                Assert.Equal(64 * 1048576, partial.Content.Headers.ContentLength);

            var path = JsonDocument.Parse(await http.GetStringAsync("/v1/connection")).RootElement;
            Assert.Equal("lan", path.GetProperty("path").GetString());
            Assert.Equal("127.0.0.1", path.GetProperty("client").GetString());
            Assert.Equal(JsonValueKind.Null, path.GetProperty("relayRegion").ValueKind);
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(dir, recursive: true);
        }
    }
}
