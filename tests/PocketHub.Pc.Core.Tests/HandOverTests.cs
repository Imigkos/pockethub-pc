using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;

namespace PocketHub.Pc.Tests;

/// <summary>The copy that runs before sign-in, and the tray app taking over from it.</summary>
public sealed class HandOverTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;
    private readonly List<WebApplication> _apps = [];

    public HandOverTests()
    {
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _settings.Update(s => s with { Port = FreePort() });
        _pairing = new Pairing(_settings, TimeProvider.System);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var app in _apps) await app.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task The_tray_app_gets_the_port_from_the_copy_before_sign_in()
    {
        WebApplication? early = null;
        var asked = 0;
        early = await StartAsync(() =>
        {
            asked++;
            _ = Task.Run(() => early!.StopAsync());
        });

        Assert.True(await HandOver.TakeOverAsync(_settings.Current));
        Assert.Equal(1, asked);
        await StartAsync(handOver: null); // The port is free: this would throw otherwise.
    }

    [Fact]
    public async Task A_caller_without_the_secret_cannot_stop_it()
    {
        var asked = 0;
        await StartAsync(() => asked++);

        Assert.False(await HandOver.TakeOverAsync(_settings.Current with { HookSecret = "wrong" }));
        Assert.Equal(0, asked);
        Assert.True(HandOver.IsListening(_settings.Current.Port));
    }

    [Fact]
    public async Task The_tray_app_itself_never_hands_over()
    {
        await StartAsync(handOver: null);
        Assert.False(await HandOver.TakeOverAsync(_settings.Current));
        Assert.True(HandOver.IsListening(_settings.Current.Port));
    }

    [Fact]
    public async Task Nothing_to_take_over_when_nothing_listens() =>
        Assert.False(await HandOver.TakeOverAsync(_settings.Current));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Status_and_launch_say_whether_someone_signed_in(bool beforeSignIn)
    {
        await StartAsync(beforeSignIn ? () => { } : null);
        using var http = PairedClient();

        var status = await http.GetFromJsonAsync<JsonElement>("/v1/status");
        Assert.Equal(!beforeSignIn, status.GetProperty("power").GetProperty("signedIn").GetBoolean());

        var launch = await http.PostAsJsonAsync("/v1/games/launch", new { uuid = "C5E1" });
        var error = (await launch.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();
        Assert.Equal(beforeSignIn ? HttpStatusCode.Conflict : HttpStatusCode.NotImplemented, launch.StatusCode);
        Assert.Equal(beforeSignIn ? "sign_in_needed" : "not_available", error);
    }

    private async Task<WebApplication> StartAsync(Action? handOver)
    {
        var apollo = new FakeApollo();
        var app = PcApi.Build(_settings, _pairing,
            new PcPlatform(apollo, apollo, new FakePower(), new FakeActivity(), TimeProvider.System, HandOver: handOver),
            IPAddress.Loopback, runChecks: false);
        _apps.Add(app);
        await app.StartAsync();
        return app;
    }

    private HttpClient PairedClient()
    {
        var token = _pairing.TryPair(_pairing.StartCode(), "Pocket Max").Token!;
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_settings.Current.Port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
