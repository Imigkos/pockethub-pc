using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace PocketHub.Pc.Tests;

internal sealed class FakeApolloControl : IApolloControl
{
    public ApolloCallResult LaunchResult { get; set; } = ApolloCallResult.Success;
    public ApolloCallResult CloseResult { get; set; } = ApolloCallResult.Success;
    public List<(string Uuid, LaunchDisplay? Display)> Launches { get; } = [];
    public int Closes;

    public Task<ApolloCallResult> LaunchAsync(string uuid, LaunchDisplay? display, CancellationToken cancellationToken)
    {
        Launches.Add((uuid, display));
        return Task.FromResult(LaunchResult);
    }

    public Task<ApolloCallResult> CloseAsync(CancellationToken cancellationToken)
    {
        Closes++;
        return Task.FromResult(CloseResult);
    }
}

internal sealed class FakeProcesses : IGameProcesses
{
    public GameProcess? Front { get; set; }
    public HashSet<int> Alive { get; } = [];
    public HashSet<int> Hung { get; } = [];
    public List<GameProcess> Killed { get; } = [];
    public bool KillWorks { get; set; } = true;

    public List<GameProcess> All { get; } = [];

    public double? Coverage { get; set; } = 1;

    public GameProcess? Foreground() => Front;
    public double? ForegroundCoverage() => Coverage;
    public GameProcess? Find(int pid) => All.FirstOrDefault(p => p.Pid == pid);
    public bool IsAlive(GameProcess process) => Alive.Contains(process.Pid);
    public bool IsResponding(GameProcess process) => !Hung.Contains(process.Pid);

    public bool Kill(GameProcess process)
    {
        Killed.Add(process);
        if (KillWorks) Alive.Remove(process.Pid);
        return KillWorks;
    }
}

public class GameControlTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-16T10:00:00Z"));
    private readonly FakeApolloControl _apollo = new();
    private readonly FakeProcesses _processes = new();
    private readonly StreamTracker _stream;
    private readonly GameControl _games;

    public GameControlTests()
    {
        _stream = new StreamTracker(_time);
        _games = new GameControl(_stream, _time, NullLogger<GameControl>.Instance, _apollo, _processes);
    }

    private GameProcess Process(int pid, string name, TimeSpan startedAgo = default, string? path = null)
    {
        var process = new GameProcess(pid, name, _time.GetUtcNow() - startedAgo, path ?? $@"D:\Games\{name}.exe");
        _processes.Alive.Add(pid);
        return process;
    }

    [Fact]
    public async Task Launch_asks_Apollo_at_the_handhelds_size_and_waits_for_the_game_window()
    {
        var display = LaunchDisplay.From(1920, 1080, 120, false);
        var result = await _games.LaunchAsync("UUID-1", display, replace: false, default);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(("UUID-1", display), _apollo.Launches.Single());
        Assert.Equal(LaunchPhase.Starting, _games.Launch!.State);

        // Apollo's hook reports the web launch: nobody watches yet.
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), StreamTracker.WebLaunchClient);
        _time.Advance(TimeSpan.FromSeconds(2));
        _processes.Front = Process(10, "explorer");
        _games.Tick();
        Assert.Equal(LaunchPhase.Starting, _games.Launch!.State);
        Assert.Equal("Hades", _games.Launch.Name);

        _time.Advance(TimeSpan.FromSeconds(6));
        _processes.Front = Process(42, "Hades", TimeSpan.FromSeconds(3));
        _games.Tick();
        Assert.Equal(LaunchPhase.Ready, _games.Launch!.State);
        Assert.Equal(42, _games.GameProcess!.Pid);
    }

    private void After(double seconds)
    {
        _time.Advance(TimeSpan.FromSeconds(seconds));
        _games.Tick();
    }

    [Fact]
    public void The_game_is_on_screen_once_its_window_has_filled_it_for_a_moment()
    {
        var shown = 0;
        _games.GameShown += () => shown++;
        Assert.Equal(GameScreen.None, _games.Screen);
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        Assert.Equal(GameScreen.Starting, _games.Screen);

        _processes.Front = Process(10, "explorer");
        After(2);
        // A splash window first, then the game, which leaves the screen once while it switches display mode.
        _processes.Front = Process(42, "Hades");
        _processes.Coverage = 0.2;
        After(2);
        _processes.Coverage = 1;
        After(0.5);
        _processes.Front = Process(10, "explorer");
        After(1);
        _processes.Front = Process(42, "Hades");
        After(0.5);
        After(1);
        Assert.Equal(GameScreen.Starting, _games.Screen);
        After(0.5);
        Assert.Equal(GameScreen.Ready, _games.Screen);

        // Leaving the game later doesn't bring the loading screen back.
        _processes.Front = Process(10, "explorer");
        After(2);
        _stream.Apply(ApolloEvent.Pause, null, null);
        _stream.Apply(ApolloEvent.Resume, null, "Pocket Max");
        After(2);
        Assert.Equal(GameScreen.Ready, _games.Screen);
        Assert.Equal(1, shown);

        // Another game starts over, even before the next check.
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-2", "Celeste"), "Pocket Max");
        Assert.Equal(GameScreen.Starting, _games.Screen);
        _stream.Apply(ApolloEvent.Stop, null, null);
        Assert.Equal(GameScreen.None, _games.Screen);
    }

    [Theory]
    [InlineData(0.4)]
    [InlineData(null)]
    public void A_window_that_stays_small_is_shown_after_a_while(double? coverage)
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        _processes.Front = Process(42, "HadesLauncher");
        _processes.Coverage = coverage;
        After(1);
        After(9);
        Assert.Equal(GameScreen.Starting, _games.Screen);
        After(1);
        Assert.Equal(GameScreen.Ready, _games.Screen);
    }

    [Fact]
    public void The_screen_is_never_held_back_for_longer_than_the_timeout_and_Desktop_not_at_all()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        After(59);
        Assert.Equal(GameScreen.Starting, _games.Screen);
        After(1);
        Assert.Equal(GameScreen.Ready, _games.Screen);

        _stream.Apply(ApolloEvent.Start, new StreamGame(null, "Desktop"), "Pocket Max");
        After(2);
        Assert.Equal(GameScreen.None, _games.Screen);
    }

    [Fact]
    public async Task Launch_is_ready_anyway_when_no_window_shows()
    {
        await _games.LaunchAsync("UUID-1", null, false, default);
        _time.Advance(GameControl.ReadyTimeout);
        _games.Tick();
        Assert.Equal(LaunchPhase.Ready, _games.Launch!.State);
        Assert.NotNull(_games.Launch.Message);

        _time.Advance(GameControl.ShowFinishedFor + TimeSpan.FromSeconds(1));
        Assert.Null(_games.Launch);
    }

    [Fact]
    public async Task Launching_the_running_game_is_ready_at_once()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        var result = await _games.LaunchAsync("uuid-1", null, false, default);
        Assert.Equal(LaunchOutcome.AlreadyRunning, result.Outcome);
        Assert.Empty(_apollo.Launches);
        Assert.Equal(LaunchPhase.Ready, _games.Launch!.State);
    }

    [Fact]
    public async Task Another_running_game_is_only_closed_when_asked()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-2", "Celeste"), "Pocket Max");

        var refused = await _games.LaunchAsync("UUID-1", null, replace: false, default);
        Assert.Equal(LaunchOutcome.OtherGameRunning, refused.Outcome);
        Assert.Equal("Celeste", refused.Running!.Name);
        Assert.Equal(0, _apollo.Closes);

        var replaced = await _games.LaunchAsync("UUID-1", null, replace: true, default);
        Assert.Equal(LaunchOutcome.Started, replaced.Outcome);
        Assert.Equal(1, _apollo.Closes);
    }

    [Theory]
    [InlineData(ApolloCallOutcome.NoLogin, LaunchOutcome.ApolloLoginMissing)]
    [InlineData(ApolloCallOutcome.LoginRejected, LaunchOutcome.ApolloLoginRejected)]
    [InlineData(ApolloCallOutcome.Refused, LaunchOutcome.ApolloRefused)]
    [InlineData(ApolloCallOutcome.Unreachable, LaunchOutcome.ApolloUnreachable)]
    public async Task Apollo_failures_are_reported(ApolloCallOutcome apollo, LaunchOutcome expected)
    {
        _apollo.LaunchResult = new ApolloCallResult(apollo, "nope");
        var result = await _games.LaunchAsync("UUID-1", null, false, default);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(LaunchPhase.Failed, _games.Launch!.State);
        Assert.Equal("nope", _games.Launch.Message);
    }

    [Fact]
    public void Remembers_the_game_window_even_after_focus_moves_away()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        _time.Advance(TimeSpan.FromSeconds(20));
        _processes.Front = Process(42, "Hades", TimeSpan.FromSeconds(15));
        _games.Tick();

        // A hung game's window is replaced by Windows' ghost window, owned by dwm.
        _processes.Front = Process(7, "dwm", TimeSpan.FromDays(1), @"C:\Windows\System32\dwm.exe");
        _games.Tick();
        Assert.Equal(42, _games.GameProcess!.Pid);

        _processes.Hung.Add(42);
        Assert.False(_games.IsResponding(_games.GameProcess));
    }

    [Fact]
    public void Never_picks_a_window_that_was_open_before_the_game()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        _processes.Front = Process(55, "chrome", TimeSpan.FromHours(2));
        _games.Tick();
        Assert.Null(_games.GameProcess);
    }

    [Fact]
    public void Desktop_has_no_game_process()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-D", "Desktop"), "Pocket Max");
        _processes.Front = Process(42, "notepad", TimeSpan.Zero);
        _games.Tick();
        Assert.Null(_games.GameProcess);
    }

    [Theory]
    [InlineData("Hades", @"D:\Games\Hades.exe", 0, true)]
    [InlineData("Playnite.FullscreenApp", @"C:\Playnite\Playnite.FullscreenApp.exe", 0, false)]
    [InlineData("steam", @"C:\Steam\steam.exe", 0, false)]
    [InlineData("notepad", @"C:\Windows\System32\notepad.exe", 0, false)]
    [InlineData("Hades", @"D:\Games\Hades.exe", 3600, false)]
    [InlineData("Hades", null, 0, true)]
    public void Game_candidates(string name, string? path, int startedSecondsBeforeGame, bool expected)
    {
        var gameSince = DateTimeOffset.Parse("2026-12-16T10:00:00Z");
        var process = new GameProcess(1234, name, gameSince - TimeSpan.FromSeconds(startedSecondsBeforeGame), path);
        Assert.Equal(expected, GameControl.IsGameCandidate(process, gameSince));
    }

    [Fact]
    public async Task Kill_ends_the_game_process_and_closes_the_app_in_Apollo()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        _processes.Front = Process(42, "Hades");
        _games.Tick();

        var result = await _games.KillAsync(default);
        Assert.Equal(KillOutcome.Killed, result.Outcome);
        Assert.Equal(42, _processes.Killed.Single().Pid);
        Assert.True(result.ApolloClosed);
        Assert.Null(_games.GameProcess);
    }

    [Fact]
    public async Task Kill_without_a_known_process_still_closes_through_Apollo()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        var result = await _games.KillAsync(default);
        Assert.Equal(KillOutcome.ClosedByApollo, result.Outcome);
        Assert.Empty(_processes.Killed);
        Assert.Equal(1, _apollo.Closes);
    }

    [Fact]
    public async Task Kill_with_nothing_running_does_nothing()
    {
        var result = await _games.KillAsync(default);
        Assert.Equal(KillOutcome.NothingRunning, result.Outcome);
        Assert.Equal(0, _apollo.Closes);
    }

    [Fact]
    public async Task Kill_fails_when_neither_works()
    {
        _stream.Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        _processes.Front = Process(42, "Hades");
        _games.Tick();
        _processes.KillWorks = false;
        _apollo.CloseResult = new ApolloCallResult(ApolloCallOutcome.NoLogin, "Save the login");
        var result = await _games.KillAsync(default);
        Assert.Equal(KillOutcome.Failed, result.Outcome);
        Assert.Contains("Hades", result.Message);
    }

    [Fact]
    public void Launch_display_rejects_nonsense()
    {
        Assert.Null(LaunchDisplay.From(null, 1080, 60, false));
        Assert.Null(LaunchDisplay.From(100000, 1080, 60, false));
        Assert.Equal("mode=1920x1080x60&virtualDisplay=1&hdrMode=0", LaunchDisplay.From(1920, 1080, 0, null)!.Query());
        Assert.Equal("mode=1280x720x120&virtualDisplay=1&hdrMode=1", LaunchDisplay.From(1280, 720, 120, true)!.Query());
    }
}

public class WebLaunchTrackingTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-16T10:00:00Z"));

    [Fact]
    public void A_web_launch_counts_as_paused_until_a_client_connects()
    {
        var tracker = new StreamTracker(_time);
        var game = new StreamGame("UUID-1", "Hades");
        tracker.Apply(ApolloEvent.Start, game, StreamTracker.WebLaunchClient);
        Assert.False(tracker.Snapshot.Active);
        Assert.Equal(game, tracker.Snapshot.Game);
        Assert.Equal(_time.GetUtcNow(), tracker.Snapshot.LastEndedAt);
        var since = tracker.Snapshot.GameSince;
        Assert.Equal(_time.GetUtcNow(), since);

        _time.Advance(TimeSpan.FromSeconds(20));
        tracker.Apply(ApolloEvent.Resume, game, "Pocket Max");
        Assert.True(tracker.Snapshot.Active);
        Assert.Equal("Pocket Max", tracker.Snapshot.Client);
        Assert.Equal(since, tracker.Snapshot.GameSince);

        tracker.Apply(ApolloEvent.Pause, game, null);
        Assert.Equal(since, tracker.Snapshot.GameSince);
        tracker.Apply(ApolloEvent.Stop, game, null);
        Assert.Null(tracker.Snapshot.GameSince);
    }
}

public class ApolloWebClientTests
{
    private sealed class FakeApolloWeb : HttpMessageHandler
    {
        public string Password = "secret";
        public string? Session;
        public List<string> Calls { get; } = [];
        public int Logins;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(path);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (path == "/api/login")
            {
                Logins++;
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.GetProperty("password").GetString() != Password) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                Session = "s" + Logins;
                var ok = new HttpResponseMessage(HttpStatusCode.OK);
                ok.Headers.Add("Set-Cookie", $"auth={Session}; Secure; SameSite=Strict; Max-Age=2592000; Path=/");
                return ok;
            }
            var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join(";", values) : "";
            if (Session is null || cookie != "auth=" + Session) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (path.StartsWith("/api/apps/launch", StringComparison.Ordinal) && body.Contains("MISSING"))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"status_code\":400,\"status\":false,\"error\":\"Cannot find requested application\"}", Encoding.UTF8, "application/json"),
                };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"status\":true}") };
        }
    }

    private readonly FakeApolloWeb _web = new();
    private ApolloWebLogin? _login = new("admin", "secret");

    private ApolloWebClient Client() => new(() => "https://127.0.0.1:47990/", () => _login, _web);

    [Fact]
    public async Task Signs_in_once_and_launches_with_the_display_mode()
    {
        using var client = Client();
        var first = await client.LaunchAsync("UUID-1", LaunchDisplay.From(1920, 1080, 60, false), default);
        var second = await client.CloseAsync(default);
        Assert.True(first.Ok);
        Assert.True(second.Ok);
        Assert.Equal(1, _web.Logins);
        Assert.Contains("/api/apps/launch?mode=1920x1080x60&virtualDisplay=1&hdrMode=0", _web.Calls);
        Assert.Contains("/api/apps/close", _web.Calls);
    }

    [Fact]
    public async Task Signs_in_again_when_a_browser_took_the_session()
    {
        using var client = Client();
        await client.CloseAsync(default);
        _web.Session = "browser";
        var result = await client.CloseAsync(default);
        Assert.True(result.Ok);
        Assert.Equal(2, _web.Logins);
    }

    [Fact]
    public async Task Reports_a_missing_or_wrong_login_and_Apollos_own_error()
    {
        using var client = Client();
        _login = null;
        Assert.Equal(ApolloCallOutcome.NoLogin, (await client.CloseAsync(default)).Outcome);

        _login = new("admin", "wrong");
        Assert.Equal(ApolloCallOutcome.LoginRejected, (await client.CloseAsync(default)).Outcome);

        _login = new("admin", "secret");
        var missing = await client.LaunchAsync("MISSING", null, default);
        Assert.Equal(ApolloCallOutcome.Refused, missing.Outcome);
        Assert.Equal("Cannot find requested application", missing.Message);
    }
}

[Collection("api")] // one server at a time: each picks a free port, and two at once can pick the same
public sealed class GameApiTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-16T10:00:00Z"));
    private readonly FakeApollo _apollo = new();
    private readonly FakeApolloControl _control = new();
    private readonly FakeProcesses _processes = new();
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;
    private readonly int _port;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _token = "";

    public GameApiTests()
    {
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _pairing = new Pairing(_settings, _time);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async Task InitializeAsync()
    {
        _app = PcApi.Build(_settings, _pairing,
            new PcPlatform(_apollo, _apollo, new FakePower(), new FakeActivity(), _time, ApolloControl: _control, GameProcesses: _processes),
            IPAddress.Loopback, portOverride: _port, runChecks: false);
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var code = _pairing.StartCode();
        var paired = await _http.PostAsJsonAsync("/v1/pair", new { code, deviceName = "Pocket Max" });
        _token = (await paired.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null, bool auth = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (auth) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return _http.SendAsync(request);
    }

    [Fact]
    public async Task Launch_and_kill_need_a_paired_token()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/v1/games/launch", new { uuid = "U" }, auth: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, "/v1/games/kill", auth: false)).StatusCode);
        Assert.Empty(_control.Launches);
    }

    [Fact]
    public async Task Launch_starts_the_game_and_status_follows_it()
    {
        var response = await Send(HttpMethod.Post, "/v1/games/launch", new { uuid = "UUID-1", width = 1920, height = 1080, fps = 120, hdr = false });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(new LaunchDisplay(1920, 1080, 120, false), _control.Launches.Single().Display);

        var status = await (await Send(HttpMethod.Get, "/v1/status")).Content.ReadFromJsonAsync<JsonElement>();
        var launch = status.GetProperty("launch");
        Assert.Equal("starting", launch.GetProperty("state").GetString());
        Assert.Equal("UUID-1", launch.GetProperty("uuid").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("gameProcess").ValueKind);

        _app.Services.GetRequiredService<StreamTracker>().Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), StreamTracker.WebLaunchClient);
        _processes.Alive.Add(42);
        _processes.Hung.Add(42);
        _processes.Front = new GameProcess(42, "Hades", _time.GetUtcNow(), @"D:\Games\Hades.exe");
        _app.Services.GetRequiredService<GameControl>().Tick();

        status = await (await Send(HttpMethod.Get, "/v1/status")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ready", status.GetProperty("launch").GetProperty("state").GetString());
        Assert.Equal("Hades", status.GetProperty("launch").GetProperty("name").GetString());
        Assert.False(status.GetProperty("stream").GetProperty("active").GetBoolean());
        var process = status.GetProperty("gameProcess");
        Assert.Equal("Hades", process.GetProperty("name").GetString());
        Assert.False(process.GetProperty("responding").GetBoolean());

        var killed = await Send(HttpMethod.Post, "/v1/games/kill");
        Assert.Equal(HttpStatusCode.OK, killed.StatusCode);
        var body = await killed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("killed").GetBoolean());
        Assert.True(body.GetProperty("apolloClosed").GetBoolean());
        Assert.Equal("Hades", body.GetProperty("process").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Launch_errors_have_codes_the_handheld_can_act_on()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/v1/games/launch", new { uuid = "" })).StatusCode);

        _control.LaunchResult = new ApolloCallResult(ApolloCallOutcome.NoLogin, "Save Apollo's web login");
        var noLogin = await Send(HttpMethod.Post, "/v1/games/launch", new { uuid = "UUID-1" });
        Assert.Equal(HttpStatusCode.Conflict, noLogin.StatusCode);
        Assert.Equal("apollo_login_missing", (await noLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        _control.LaunchResult = ApolloCallResult.Success;
        _app.Services.GetRequiredService<StreamTracker>().Apply(ApolloEvent.Start, new StreamGame("UUID-2", "Celeste"), "Pocket Max");
        var busy = await Send(HttpMethod.Post, "/v1/games/launch", new { uuid = "UUID-1" });
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        var busyBody = await busy.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("game_running", busyBody.GetProperty("error").GetString());
        Assert.Equal("Celeste", busyBody.GetProperty("running").GetProperty("name").GetString());

        var same = await Send(HttpMethod.Post, "/v1/games/launch", new { uuid = "uuid-2" });
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.True((await same.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("alreadyRunning").GetBoolean());
    }

    [Fact]
    public async Task Kill_says_so_when_only_apollo_closed_the_game()
    {
        _app.Services.GetRequiredService<StreamTracker>().Apply(ApolloEvent.Start, new StreamGame("UUID-1", "Hades"), "Pocket Max");
        _processes.Alive.Add(42);
        _processes.KillWorks = false;
        _processes.Front = new GameProcess(42, "Hades", _time.GetUtcNow(), @"D:\Games\Hades.exe");

        var body = await (await Send(HttpMethod.Post, "/v1/games/kill")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("killed").GetBoolean());
        Assert.True(body.GetProperty("apolloClosed").GetBoolean());
        Assert.Equal("Windows didn't let PocketHub end Hades.", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Kill_with_nothing_running_is_a_conflict()
    {
        var response = await Send(HttpMethod.Post, "/v1/games/kill");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("nothing_running", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }
}
