using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace PocketHub.Pc.Tests;

public sealed class PlayniteStoreTests : IDisposable
{
    private const string Hades = "0f6c2f1e-1111-2222-3333-444455556666";
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-23T18:00:00Z"));
    private readonly FakeProcesses _processes = new();
    private readonly PlayniteStore _store;

    public PlayniteStoreTests() => _store = Open();

    public void Dispose() => Directory.Delete(_dir, true);

    private PlayniteStore Open() => new(Path.Combine(_dir, "playnite.json"), _time, NullLogger<PlayniteStore>.Instance, _processes);

    private PlayniteActivity Running(int pid = 0) => new()
    {
        LibraryStamp = "s1",
        Running = [new PlayniteRunningGame { Id = Hades.ToUpperInvariant(), Name = "Hades", ProcessId = pid, StartedAt = _time.GetUtcNow().ToString("O") }],
    };

    [Fact]
    public void The_library_survives_a_restart_and_is_asked_for_once()
    {
        Assert.True(_store.Apply(new PlayniteActivity { LibraryStamp = "s1" }));
        _store.Apply(new PlayniteLibrary
        {
            Stamp = "s1",
            Games =
            [
                new PlayniteLibraryGame { Id = Hades, Installed = true, Playtime = 7200, PlayCount = 3, LastPlayed = "2026-12-20T20:00:00Z", Genres = ["Roguelike", " ", "Action", "action"], Source = "Steam" },
                new PlayniteLibraryGame { Id = "not an id" },
            ],
        });
        Assert.False(_store.Apply(new PlayniteActivity { LibraryStamp = "s1" }));

        var reopened = Open();
        Assert.False(reopened.Connected);
        Assert.Equal(1, reopened.Games);
        var info = reopened.Info(Hades)!;
        Assert.True(info.Installed);
        Assert.Equal(7200, info.PlaytimeSec);
        Assert.Equal(["Action", "Roguelike"], info.Genres);
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T20:00:00Z"), info.LastPlayed);
        Assert.False(reopened.Apply(new PlayniteActivity { LibraryStamp = "s1" }));
        Assert.True(reopened.Apply(new PlayniteActivity { LibraryStamp = "s2" }));
    }

    [Fact]
    public void A_broken_saved_library_is_ignored()
    {
        File.WriteAllText(Path.Combine(_dir, "playnite.json"), "{\"games\": [");
        Assert.Equal(0, Open().Games);
    }

    [Fact]
    public void A_game_starts_and_stops()
    {
        _store.Apply(Running());
        Assert.Equal("Hades", _store.RunningGame(Hades)!.Name);
        Assert.Null(_store.StoppedAt(Hades));

        _time.Advance(TimeSpan.FromMinutes(5));
        _store.Apply(new PlayniteActivity());
        Assert.Empty(_store.Running);
        Assert.Equal(_time.GetUtcNow(), _store.StoppedAt(Hades));

        _store.Apply(new PlayniteActivity { Launching = [Hades] });
        Assert.Null(_store.StoppedAt(Hades));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_game_outlives_Playnite_for_as_long_as_its_process(bool saidGoodbye)
    {
        _processes.All.Add(new GameProcess(42, "Hades", _time.GetUtcNow(), null));
        _processes.Alive.Add(42);
        _store.Apply(Running(42));
        if (saidGoodbye) _store.Apply(new PlayniteActivity { Closing = true });
        else _time.Advance(PlayniteStore.SilentAfter);

        Assert.False(_store.Connected);
        Assert.Equal(42, _store.RunningGame(Hades)!.Process!.Pid);
        _processes.Alive.Clear();
        Assert.Empty(_store.Running);
    }

    [Fact]
    public void Installing_ends_when_Playnite_goes_silent()
    {
        _store.Apply(new PlayniteLibrary { Stamp = "s1", Games = [new PlayniteLibraryGame { Id = Hades }] });
        var idle = _store.Version;
        _store.Apply(new PlayniteActivity { Installing = [Hades] });
        Assert.True(_store.Info(Hades)!.Installing);
        Assert.Equal([Hades], _store.Installing);
        var installing = _store.Version;
        Assert.NotEqual(idle, installing);

        _time.Advance(PlayniteStore.SilentAfter);
        Assert.False(_store.Info(Hades)!.Installing);
        Assert.Empty(_store.Installing);
        Assert.NotEqual(installing, _store.Version);
    }
}

public sealed class PlayniteAddonTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("\"C:\\Users\\me\\AppData\\Local\\Playnite\\Playnite.DesktopApp.exe\" --uridata \"%1\"", @"C:\Users\me\AppData\Local\Playnite")]
    [InlineData(@"D:\My Games\Playnite\Playnite.DesktopApp.exe --uridata %1", @"D:\My Games\Playnite")]
    [InlineData("\"C:\\Other\\Thing.exe\" \"%1\"", null)]
    [InlineData(null, null)]
    public void Finds_Playnite_from_its_link_command(string? command, string? folder) =>
        Assert.Equal(folder, PlayniteAddon.ProgramFolder(command));

    [Fact]
    public void Extensions_live_with_a_portable_Playnite_or_in_app_data()
    {
        Assert.Equal(Path.Combine(_dir, "Extensions"), PlayniteAddon.ExtensionsFolder(_dir, "/appdata"));
        File.WriteAllText(Path.Combine(_dir, "unins000.exe"), "");
        Assert.Equal(Path.Combine("/appdata", "Playnite", "Extensions"), PlayniteAddon.ExtensionsFolder(_dir, "/appdata"));
    }

    [Fact]
    public void Installs_and_updates()
    {
        Assert.Null(PlayniteAddon.InstalledVersion(_dir));
        PlayniteAddon.Install(_dir, Files("1.0"));
        Assert.Equal("1.0", PlayniteAddon.InstalledVersion(_dir));
        PlayniteAddon.Install(_dir, Files("1.1"));
        Assert.Equal("1.1", PlayniteAddon.InstalledVersion(_dir));
        PlayniteAddon.Install(_dir, Files("1.2"));
        var folder = Path.Combine(_dir, PlayniteAddon.FolderName);
        Assert.Equal("1.2", File.ReadAllText(Path.Combine(folder, "PocketHubPlaynite.dll")));
        // Only the copy just replaced is kept, in case Playnite has it open.
        Assert.Equal(2, Directory.GetFiles(folder, "*.old").Length);
    }

    private static Dictionary<string, byte[]> Files(string version) => new()
    {
        [PlayniteAddon.Manifest] = System.Text.Encoding.UTF8.GetBytes($"Id: PocketHub_PC\nVersion: {version}\n"),
        ["PocketHubPlaynite.dll"] = System.Text.Encoding.UTF8.GetBytes(version),
    };
}

[Collection("api")] // one server at a time: each picks a free port, and two at once can pick the same
public sealed class PlayniteApiTests : IAsyncLifetime
{
    private const string Hades = "0f6c2f1e-1111-2222-3333-444455556666";
    private const string HadesUuid = "C5E1AAAA-0000-0000-0000-000000000002";
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-23T18:00:00Z"));
    private readonly FakeApollo _apollo = new();
    private readonly FakeApolloControl _control = new();
    private readonly FakeProcesses _processes = new();
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _token = null!;

    public PlayniteApiTests()
    {
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _pairing = new Pairing(_settings, _time);
    }

    public async Task InitializeAsync()
    {
        var config = Directory.CreateDirectory(Path.Combine(_dir, "Apollo", "config")).FullName;
        File.WriteAllText(Path.Combine(config, "apps.json"), JsonSerializer.Serialize(new
        {
            apps = new[]
            {
                new { name = "Hades", uuid = HadesUuid, cmd = $"playnite://play/{Hades}" },
                new { name = "Other", uuid = "OTHER", cmd = "other.exe" },
            },
        }));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        _app = PcApi.Build(_settings, _pairing, new PcPlatform(_apollo, _apollo, new FakePower(), new FakeActivity(), _time,
            new FakeApolloFiles(Path.Combine(config, "sunshine.conf")), _control, _processes), IPAddress.Loopback, portOverride: port, runChecks: false);
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        var paired = await _http.PostAsJsonAsync("/v1/pair", new { code = _pairing.StartCode() });
        _token = (await paired.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        await _app.Services.GetRequiredService<AppLibrary>().RefreshAsync(default);
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
        Directory.Delete(_dir, true);
    }

    // The add-on's serializer writes the names as they are in the contract, in PascalCase.
    private Task<HttpResponseMessage> Report(string route, object body, string? secret = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/local/playnite/{route}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(PcApi.HookHeader, secret ?? _settings.Current.HookSecret);
        return _http.SendAsync(request);
    }

    private async Task<JsonElement> Get(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private PlayniteActivity RunningHades(int pid, string? folder = null) => new()
    {
        AddonVersion = "1.0",
        Running = [new PlayniteRunningGame { Id = Hades, Name = "Hades", ProcessId = pid, InstallDirectory = folder, StartedAt = _time.GetUtcNow().ToString("O") }],
    };

    private GameProcess Process(int pid, string path)
    {
        var process = new GameProcess(pid, path.Split('\\')[^1], _time.GetUtcNow(), path);
        _processes.All.Add(process);
        _processes.Alive.Add(pid);
        return process;
    }

    private StreamTracker Stream => _app.Services.GetRequiredService<PcSupervisor>().Stream;
    private GameControl Games => _app.Services.GetRequiredService<GameControl>();

    [Fact]
    public async Task Reports_need_the_secret()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Report("activity", new PlayniteActivity(), "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Report("library", new PlayniteLibrary(), "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Report("library", new { })).StatusCode);
    }

    [Fact]
    public async Task A_large_library_reaches_the_handheld_with_a_new_revision()
    {
        var before = await Get("/v1/library");
        Assert.Equal(JsonValueKind.Null, before.GetProperty("games")[0].GetProperty("playnite").ValueKind);

        var reply = await (await Report("activity", new PlayniteActivity { LibraryStamp = "s1" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(reply.GetProperty("sendLibrary").GetBoolean());
        var games = Enumerable.Range(0, 3000).Select(_ => new PlayniteLibraryGame { Id = Guid.NewGuid().ToString(), Genres = ["Puzzle"] })
            .Append(new PlayniteLibraryGame { Id = Hades, Installed = true, Playtime = 7200, Genres = ["Action"], Source = "Steam" }).ToList();
        (await Report("library", new PlayniteLibrary { Stamp = "s1", Games = games })).EnsureSuccessStatusCode();

        var after = await Get("/v1/library");
        Assert.NotEqual(before.GetProperty("revision").GetString(), after.GetProperty("revision").GetString());
        var hades = after.GetProperty("games")[0].GetProperty("playnite");
        Assert.True(hades.GetProperty("installed").GetBoolean());
        Assert.Equal(7200, hades.GetProperty("playtimeSec").GetInt64());
        Assert.Equal("Action", hades.GetProperty("genres")[0].GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("games")[1].GetProperty("playnite").ValueKind);

        var status = (await Get("/v1/status")).GetProperty("playnite");
        Assert.True(status.GetProperty("connected").GetBoolean());
        Assert.Equal(3001, status.GetProperty("games").GetInt32());
    }

    [Fact]
    public async Task An_app_without_a_link_is_found_by_its_uuid()
    {
        const string celeste = "aaaa2f1e-1111-2222-3333-444455556666";
        var apps = Path.Combine(_dir, "Apollo", "config", "apps.json");
        File.WriteAllText(apps, JsonSerializer.Serialize(new { apps = new[] { new { name = "Celeste", uuid = celeste.ToUpperInvariant() } } }));
        File.SetLastWriteTimeUtc(apps, DateTime.UtcNow.AddDays(1));
        await Report("library", new PlayniteLibrary { Stamp = "s1", Games = [new PlayniteLibraryGame { Id = celeste, Playtime = 60 }] });
        Assert.Equal(60, (await Get("/v1/library")).GetProperty("games")[0].GetProperty("playnite").GetProperty("playtimeSec").GetInt64());
    }

    [Fact]
    public async Task Force_close_ends_the_process_Playnite_reports_not_the_window_in_front()
    {
        Stream.Apply(ApolloEvent.Start, new StreamGame(HadesUuid, "Hades"), "Pocket Max");
        Process(42, @"D:\Games\Hades\Hades.exe");
        _processes.Front = Process(50, @"C:\Tools\Overlay.exe");
        await Report("activity", RunningHades(42));
        Games.Tick();
        Assert.Equal(42, Games.GameProcess!.Pid);
    }

    [Fact]
    public async Task A_window_from_the_games_folder_beats_its_launcher()
    {
        Stream.Apply(ApolloEvent.Start, new StreamGame(HadesUuid, "Hades"), "Pocket Max");
        Process(42, @"D:\Games\Hades\Launcher.exe");
        await Report("activity", RunningHades(42, @"D:\Games\Hades\"));
        _processes.Front = Process(43, @"D:\Games\Hades\bin\Hades.exe");
        Games.Tick();
        Assert.Equal(43, Games.GameProcess!.Pid);

        // It stays the game when something else comes to the front.
        _processes.Front = Process(50, @"D:\Games\Hades 2\Hades2.exe");
        Games.Tick();
        Assert.Equal(43, Games.GameProcess!.Pid);
    }

    [Fact]
    public async Task A_game_quit_on_the_PC_is_no_longer_running_and_starts_again()
    {
        Stream.Apply(ApolloEvent.Start, new StreamGame(HadesUuid, "Hades"), "Pocket Max");
        Process(42, @"D:\Games\Hades\Hades.exe");
        await Report("activity", RunningHades(42));
        Games.Tick();
        Assert.False(Games.GameEnded);

        _time.Advance(TimeSpan.FromMinutes(30));
        _processes.Alive.Clear();
        await Report("activity", new PlayniteActivity());
        var changes = 0;
        Games.GameEndedChanged += () => changes++;
        Games.Tick();
        _time.Advance(GameControl.StartSlack);
        Games.Tick();
        Games.Tick();
        Assert.Equal(1, changes);
        Assert.Equal(JsonValueKind.Null, (await Get("/v1/status")).GetProperty("stream").GetProperty("game").ValueKind);

        var result = await Games.LaunchAsync(HadesUuid, null, replace: false, default);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(1, _control.Closes);
        Assert.Equal(HadesUuid, _control.Launches.Single().Uuid);
    }

    [Fact]
    public async Task A_launcher_that_exits_does_not_end_the_game()
    {
        Stream.Apply(ApolloEvent.Start, new StreamGame(HadesUuid, "Hades"), "Pocket Max");
        Process(42, @"D:\Games\Hades\Launcher.exe");
        await Report("activity", RunningHades(42));
        _processes.Alive.Remove(42);
        _processes.Front = Process(43, @"E:\Store\Hades.exe");
        await Report("activity", new PlayniteActivity());
        _time.Advance(TimeSpan.FromMinutes(1));
        Games.Tick();
        Assert.False(Games.GameEnded);
    }
}
