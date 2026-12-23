using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace PocketHub.Pc.Tests;

internal sealed class FakePower : IPowerControl
{
    public int Sleeps;
    public void Sleep() => Interlocked.Increment(ref Sleeps);
}

internal sealed class FakeActivity : IUserActivity
{
    public TimeSpan IdleTime { get; set; }
}

internal sealed class FakeApollo : IApolloService, IApolloProbe
{
    public ServiceState State { get; set; } = ServiceState.Running;
    public ServerInfo? Info { get; set; } = new("PC", "7.1", "HOST-ID");
    public int Starts, Restarts;
    public void Start() => Starts++;
    public void Restart() => Restarts++;
    public Task<ServerInfo?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Info);
}

[Collection("api")] // one server at a time: each picks a free port, and two at once can pick the same
public sealed class ApiTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
    private readonly FakePower _power = new();
    private readonly FakeActivity _activity = new();
    private readonly FakeApollo _apollo = new();
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;
    private readonly int _port = FreePort();
    private readonly int _solPort = FreePort();
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private HttpClient _sol = null!;

    public ApiTests()
    {
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _settings.Update(s => s with { SolCompat = s.SolCompat with { Enabled = true } });
        _pairing = new Pairing(_settings, _time);
    }

    public async Task InitializeAsync()
    {
        _app = PcApi.Build(_settings, _pairing, new PcPlatform(_apollo, _apollo, _power, _activity, _time),
            IPAddress.Loopback, portOverride: _port, solPortOverride: _solPort, runChecks: false);
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        _sol = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_solPort}") };
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
        _sol.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<string> PairAsync()
    {
        var code = _pairing.StartCode();
        var response = await _http.PostAsJsonAsync("/v1/pair", new { code, deviceName = "Pocket Max" });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("token").GetString()!;
    }

    private HttpRequestMessage Authed(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [Fact]
    public async Task Health_needs_no_token()
    {
        var body = await _http.GetFromJsonAsync<JsonElement>("/v1/health");
        Assert.Equal("pockethub-pc", body.GetProperty("service").GetString());
    }

    [Fact]
    public async Task Pairing_while_closed_is_refused()
    {
        var response = await _http.PostAsJsonAsync("/v1/pair", new { code = "123456" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Status_needs_a_paired_token()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Authed(HttpMethod.Get, "/v1/status", "nope"))).StatusCode);
    }

    [Fact]
    public async Task Handheld_can_unpair_itself()
    {
        var token = await PairAsync();
        var other = await PairAsync();
        Assert.Equal(2, _settings.Current.Devices.Count);

        var response = await _http.SendAsync(Authed(HttpMethod.Delete, "/v1/pair", token));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Single(_settings.Current.Devices);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Authed(HttpMethod.Get, "/v1/status", token))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Authed(HttpMethod.Get, "/v1/status", other))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Authed(HttpMethod.Delete, "/v1/pair", token))).StatusCode);
    }

    [Fact]
    public async Task Status_reports_apollo_and_the_streamed_game()
    {
        var token = await PairAsync();
        await _app.Services.GetRequiredService<PcSupervisor>().TickAsync(default);
        await PostHookAsync(new { @event = "start", appUuid = "UUID-1", appName = "Hades", client = "Pocket Max" });

        var response = await _http.SendAsync(Authed(HttpMethod.Get, "/v1/status", token));
        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(1, status.GetProperty("schema").GetInt32());
        Assert.Equal("awake", status.GetProperty("power").GetProperty("state").GetString());
        var apollo = status.GetProperty("apollo");
        Assert.True(apollo.GetProperty("ready").GetBoolean());
        Assert.Equal("running", apollo.GetProperty("service").GetString());
        Assert.Equal("HOST-ID", apollo.GetProperty("hostId").GetString());
        Assert.Equal("ok", apollo.GetProperty("watchdog").GetProperty("health").GetString());
        var stream = status.GetProperty("stream");
        Assert.True(stream.GetProperty("active").GetBoolean());
        Assert.Equal("Hades", stream.GetProperty("game").GetProperty("name").GetString());
        Assert.Equal("UUID-1", stream.GetProperty("game").GetProperty("uuid").GetString());
    }

    [Fact]
    public async Task Sleep_answers_first_then_sleeps()
    {
        var token = await PairAsync();
        var response = await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep", token));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(0, _power.Sleeps);

        // A second request while one is pending doesn't sleep twice.
        await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep", token));
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Sleep_without_token_does_nothing()
    {
        var response = await _http.PostAsync("/v1/sleep", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(0, _power.Sleeps);
    }

    [Fact]
    public async Task UpSnap_sleep_needs_basic_auth()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _sol.GetAsync("/sleep?format=JSON")).StatusCode);

        var sol = _settings.Current.SolCompat;
        var request = new HttpRequestMessage(HttpMethod.Get, "/sleep?format=JSON");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{sol.User}:{sol.Password}")));
        var response = await _sol.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sleep", body.GetProperty("message").GetString());

        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Each_port_serves_only_its_own_routes()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/sleep")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _sol.GetAsync("/v1/health")).StatusCode);
    }

    [Fact]
    public async Task Hook_needs_the_local_secret()
    {
        var response = await _http.PostAsJsonAsync("/local/apollo-event", new { @event = "start", appName = "x" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(_app.Services.GetRequiredService<PcSupervisor>().Stream.Snapshot.Active);
    }

    [Fact]
    public async Task Hook_client_reports_apollo_environment()
    {
        var settings = _settings.Current with { Port = _port };
        var env = new Dictionary<string, string> { ["APOLLO_APP_UUID"] = "UUID-9", ["APOLLO_APP_NAME"] = "Celeste", ["APOLLO_CLIENT_NAME"] = "Pocket Max" };
        Assert.True(await HookClient.SendAsync(settings, "start", k => env.GetValueOrDefault(k)));

        var snapshot = _app.Services.GetRequiredService<PcSupervisor>().Stream.Snapshot;
        Assert.True(snapshot.Active);
        Assert.Equal(new StreamGame("UUID-9", "Celeste"), snapshot.Game);
        Assert.Equal("Pocket Max", snapshot.Client);
    }

    [Fact]
    public async Task Idle_sleep_after_stream_end()
    {
        var supervisor = _app.Services.GetRequiredService<PcSupervisor>();
        await PostHookAsync(new { @event = "start", appName = "Hades" });
        await PostHookAsync(new { @event = "stop", appName = "Hades" });
        _activity.IdleTime = TimeSpan.FromHours(1);

        var warnings = 0;
        supervisor.IdleSleepWarning += _ => warnings++;
        _time.Advance(TimeSpan.FromMinutes(19.5));
        await supervisor.TickAsync(default);
        Assert.Equal(1, warnings);
        Assert.Equal(0, _power.Sleeps);

        _time.Advance(TimeSpan.FromMinutes(1));
        await supervisor.TickAsync(default);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);

        // Fires once per stream: after wake, nothing happens until the next stream ends.
        supervisor.NoteResume();
        _time.Advance(TimeSpan.FromHours(1));
        await supervisor.TickAsync(default);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Handheld_can_stop_the_idle_sleep()
    {
        var token = await PairAsync();
        var supervisor = _app.Services.GetRequiredService<PcSupervisor>();
        IdleSleepCanceller? cancelledBy = null;
        supervisor.IdleSleepCancelled += by => cancelledBy = by;
        await PostHookAsync(new { @event = "start", appName = "Hades" });
        await PostHookAsync(new { @event = "stop", appName = "Hades" });
        _activity.IdleTime = TimeSpan.FromHours(1);
        _time.Advance(TimeSpan.FromMinutes(5));
        await supervisor.TickAsync(default);
        Assert.NotNull(await SleepAtAsync(token));

        var response = await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep/cancel", token));
        response.EnsureSuccessStatusCode();
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cancelled").GetBoolean());
        Assert.Equal(IdleSleepCanceller.Handheld, cancelledBy);
        Assert.Null(await SleepAtAsync(token));

        // Stays awake past the old deadline; nothing left to cancel.
        _time.Advance(TimeSpan.FromHours(1));
        await supervisor.TickAsync(default);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(0, _power.Sleeps);
        var again = await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep/cancel", token));
        Assert.False((await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cancelled").GetBoolean());

        // The next stream arms it again.
        await PostHookAsync(new { @event = "start", appName = "Hades" });
        await PostHookAsync(new { @event = "stop", appName = "Hades" });
        _time.Advance(TimeSpan.FromMinutes(21));
        await supervisor.TickAsync(default);
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Stopping_idle_sleep_in_its_last_seconds_still_works()
    {
        var token = await PairAsync();
        var supervisor = _app.Services.GetRequiredService<PcSupervisor>();
        await PostHookAsync(new { @event = "stop", appName = "Hades" });
        _activity.IdleTime = TimeSpan.FromHours(1);
        _time.Advance(TimeSpan.FromMinutes(21));
        await supervisor.TickAsync(default);
        Assert.True(supervisor.SleepPending);

        await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep/cancel", token));
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(0, _power.Sleeps);
        Assert.False(supervisor.SleepPending);
    }

    [Fact]
    public async Task Stopping_sleep_never_cancels_a_sleep_someone_asked_for()
    {
        var token = await PairAsync();
        await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep", token));
        await _http.SendAsync(Authed(HttpMethod.Post, "/v1/sleep/cancel", token));
        _time.Advance(PcSupervisor.SleepDelay);
        Assert.Equal(1, _power.Sleeps);
    }

    [Fact]
    public async Task Stopping_sleep_needs_a_paired_token()
    {
        var response = await _http.PostAsync("/v1/sleep/cancel", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<JsonElement?> SleepAtAsync(string token)
    {
        var response = await _http.SendAsync(Authed(HttpMethod.Get, "/v1/status", token));
        var sleepAt = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("autoSleep").GetProperty("sleepAt");
        return sleepAt.ValueKind == JsonValueKind.Null ? null : sleepAt;
    }

    [Fact]
    public async Task Watchdog_restarts_a_hung_apollo()
    {
        var supervisor = _app.Services.GetRequiredService<PcSupervisor>();
        _apollo.Info = null;
        _time.Advance(ApolloWatchdog.Grace);
        for (var i = 0; i < ApolloWatchdog.FailuresBeforeRestart; i++)
            await supervisor.TickAsync(default);
        Assert.Equal(1, _apollo.Restarts);
    }

    private async Task PostHookAsync(object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/local/apollo-event") { Content = JsonContent.Create(body) };
        request.Headers.Add(PcApi.HookHeader, _settings.Current.HookSecret);
        (await _http.SendAsync(request)).EnsureSuccessStatusCode();
    }
}

public sealed class HookClientTests
{
    [Fact]
    public async Task Fails_quietly_when_the_tray_app_is_not_running()
    {
        var settings = new PcSettings { Port = 1, HookSecret = "x" };
        Assert.False(await HookClient.SendAsync(settings, "start", _ => null));
    }

    [Fact]
    public async Task Ignores_unknown_events()
    {
        Assert.False(await HookClient.SendAsync(new PcSettings { HookSecret = "x" }, "bogus", _ => null));
    }
}
