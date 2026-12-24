using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace PocketHub.Pc.Tests;

internal sealed class FakeApolloFiles(string? configFile) : IApolloFiles
{
    public string? Path { get; set; } = configFile;
    public string? ConfigFile() => Path;
}

public sealed class LibraryParsingTests
{
    [Fact]
    public void Parses_apollo_apps_with_playnite_links()
    {
        var apps = AppLibrary.ParseApps("""
            {
              "env": {},
              "apps": [
                { "name": "Desktop", "image-path": "desktop.png", "uuid": "aaaaaaaa-0000-0000-0000-000000000001" },
                { "name": "Hades", "uuid": "c5e1aaaa-0000-0000-0000-000000000002",
                  "cmd": "powershell -Command Start-Process 'playnite://play/0F6C2F1E-1111-2222-3333-444455556666'",
                  "image-path": "C:\\covers\\hades.png" },
                { "name": "Old sync", "detached": ["\"playnite://playnite/start/{0f6c2f1e-aaaa-bbbb-cccc-ddddeeeeffff}\""] },
                { "name": "  ", "uuid": "skip-blank-name" },
                { "name": "Hades again", "uuid": "C5E1AAAA-0000-0000-0000-000000000002" },
                42,
              ]
            }
            """);

        Assert.Equal(3, apps.Count);
        var desktop = apps[0];
        Assert.True(desktop.Desktop);
        Assert.Equal("AAAAAAAA-0000-0000-0000-000000000001", desktop.Id);

        var hades = apps[1];
        Assert.False(hades.Desktop);
        Assert.Equal("C5E1AAAA-0000-0000-0000-000000000002", hades.Uuid);
        Assert.Equal("0f6c2f1e-1111-2222-3333-444455556666", hades.PlayniteId);
        Assert.Equal("C:\\covers\\hades.png", hades.ImagePath);

        var old = apps[2];
        Assert.Null(old.Uuid);
        Assert.Equal("name:old sync", old.Id);
        Assert.Equal("0f6c2f1e-aaaa-bbbb-cccc-ddddeeeeffff", old.PlayniteId);
    }

    [Fact]
    public void Apps_without_a_list_are_refused()
    {
        Assert.Throws<InvalidDataException>(() => AppLibrary.ParseApps("""{"env":{}}"""));
    }

    [Fact]
    public void Apps_file_follows_file_apps_in_sunshine_conf()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var conf = Path.Combine(dir, "sunshine.conf");
            Assert.Equal(Path.Combine(dir, "apps.json"), AppLibrary.AppsFile(conf, dir));
            File.WriteAllText(conf, "port = 47989\nfile_apps = my-apps.json\n");
            Assert.Equal(Path.Combine(dir, "my-apps.json"), AppLibrary.AppsFile(conf, dir));
            var absolute = Path.Combine(dir, "elsewhere", "apps.json");
            File.WriteAllText(conf, $"file_apps = {absolute}\n");
            Assert.Equal(absolute, AppLibrary.AppsFile(conf, dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Apollo_placeholder_art_is_no_cover()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var assets = Directory.CreateDirectory(Path.Combine(dir, "assets")).FullName;
            File.WriteAllBytes(Path.Combine(assets, "box.png"), LibraryApiTests.Png(1));
            File.WriteAllBytes(Path.Combine(assets, "desktop.png"), LibraryApiTests.Png(2));
            Assert.Null(AppLibrary.ResolveImage("box.png", dir, assets));
            Assert.Null(AppLibrary.ResolveImage(null, dir, assets));
            Assert.Null(AppLibrary.ResolveImage("missing.png", dir, assets));
            Assert.Equal(Path.Combine(assets, "desktop.png"), AppLibrary.ResolveImage("desktop.png", dir, assets));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Image_type_comes_from_the_bytes()
    {
        Assert.Equal("image/png", AppLibrary.ImageType(LibraryApiTests.Png(0)));
        Assert.Equal("image/jpeg", AppLibrary.ImageType(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }));
        Assert.Null(AppLibrary.ImageType("<html>"u8));
    }
}

[Collection("api")] // one server at a time: each picks a free port, and two at once can pick the same
public sealed class LibraryApiTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly string _config;
    private readonly string _assets;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
    private readonly FakeApollo _apollo = new();
    private readonly FakeApolloFiles _files;
    private readonly SettingsStore _settings;
    private readonly Pairing _pairing;
    private readonly int _port = FreePort();
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _token = null!;

    public LibraryApiTests()
    {
        _config = Directory.CreateDirectory(Path.Combine(_dir, "Apollo", "config")).FullName;
        _assets = Directory.CreateDirectory(Path.Combine(_dir, "Apollo", "assets")).FullName;
        _files = new FakeApolloFiles(Path.Combine(_config, "sunshine.conf"));
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _pairing = new Pairing(_settings, _time);
    }

    public async Task InitializeAsync()
    {
        _app = PcApi.Build(_settings, _pairing, new PcPlatform(_apollo, _apollo, new FakePower(), new FakeActivity(), _time, _files),
            IPAddress.Loopback, portOverride: _port, runChecks: false);
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        var code = _pairing.StartCode();
        var paired = await _http.PostAsJsonAsync("/v1/pair", new { code });
        _token = (await paired.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>A tiny fake PNG: the PNG signature followed by a marker byte.</summary>
    internal static byte[] Png(byte marker) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, marker];

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private void WriteApps(params object[] apps)
    {
        var path = Path.Combine(_config, "apps.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { env = new { }, apps }));
        // Make sure a rewrite within the same clock tick still looks like a new file version.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(Random.Shared.Next(1, 100000)));
    }

    private HttpRequestMessage Authed(string path, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? _token);
        return request;
    }

    [Fact]
    public async Task Library_needs_a_paired_token()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/v1/library")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Authed("/v1/library", "nope"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync($"/v1/library/covers/{new string('a', 64)}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/v1/events")).StatusCode);
    }

    [Fact]
    public async Task Library_lists_apollo_apps_with_covers()
    {
        var cover = Png(7);
        var coverPath = Path.Combine(_dir, "hades.png");
        File.WriteAllBytes(coverPath, cover);
        File.WriteAllBytes(Path.Combine(_assets, "desktop.png"), Png(1));
        WriteApps(
            new Dictionary<string, object> { ["name"] = "Desktop", ["image-path"] = "desktop.png", ["uuid"] = "aaaa-1" },
            new Dictionary<string, object>
            {
                ["name"] = "Hades", ["uuid"] = "c5e1-2", ["image-path"] = coverPath,
                ["cmd"] = "Start-Process 'playnite://play/0f6c2f1e-1111-2222-3333-444455556666'",
            },
            new Dictionary<string, object> { ["name"] = "No Art", ["image-path"] = "box.png" });

        var response = await _http.SendAsync(Authed("/v1/library"));
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(1, body.GetProperty("schema").GetInt32());
        Assert.Equal("apollo", body.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("problem").ValueKind);
        var revision = body.GetProperty("revision").GetString()!;
        Assert.Equal($"\"{revision}\"", response.Headers.ETag?.Tag);

        var games = body.GetProperty("games").EnumerateArray().ToList();
        Assert.Equal(3, games.Count);
        Assert.True(games[0].GetProperty("desktop").GetBoolean());
        Assert.Equal("C5E1-2", games[1].GetProperty("id").GetString());
        Assert.Equal("C5E1-2", games[1].GetProperty("uuid").GetString());
        Assert.Equal("0f6c2f1e-1111-2222-3333-444455556666", games[1].GetProperty("playniteId").GetString());
        Assert.Equal(Sha(cover), games[1].GetProperty("cover").GetString());
        Assert.Equal("name:no art", games[2].GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, games[2].GetProperty("cover").ValueKind);

        var image = await _http.SendAsync(Authed($"/v1/library/covers/{Sha(cover)}"));
        image.EnsureSuccessStatusCode();
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(cover, await image.Content.ReadAsByteArrayAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Authed($"/v1/library/covers/{new string('b', 64)}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Authed("/v1/library/covers/..%2F..%2Fsecret"))).StatusCode);
    }

    [Fact]
    public async Task Unchanged_library_answers_not_modified()
    {
        WriteApps(new { name = "Hades", uuid = "C5E1" });
        var first = await _http.SendAsync(Authed("/v1/library"));
        var etag = first.Headers.ETag!;

        var again = Authed("/v1/library");
        again.Headers.IfNoneMatch.Add(etag);
        Assert.Equal(HttpStatusCode.NotModified, (await _http.SendAsync(again)).StatusCode);

        WriteApps(new { name = "Hades", uuid = "C5E1" }, new { name = "Celeste", uuid = "CE1E" });
        var changed = Authed("/v1/library");
        changed.Headers.IfNoneMatch.Add(etag);
        var response = await _http.SendAsync(changed);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(etag, response.Headers.ETag);
    }

    [Fact]
    public async Task Missing_apollo_gives_an_empty_library_with_a_reason()
    {
        _files.Path = null;
        var body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("apollo_not_found", body.GetProperty("problem").GetString());
        Assert.Equal(0, body.GetProperty("games").GetArrayLength());

        _files.Path = Path.Combine(_config, "sunshine.conf");
        body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("apps_unreadable", body.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task A_half_written_apps_file_keeps_the_last_good_library()
    {
        WriteApps(new { name = "Hades", uuid = "C5E1" });
        await _http.SendAsync(Authed("/v1/library"));
        File.WriteAllText(Path.Combine(_config, "apps.json"), """{"apps": [{"name": "Hades", """);
        File.SetLastWriteTimeUtc(Path.Combine(_config, "apps.json"), DateTime.UtcNow.AddDays(1));

        var body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, body.GetProperty("problem").ValueKind);
        Assert.Equal(1, body.GetProperty("games").GetArrayLength());
    }

    [Fact]
    public async Task An_apps_file_that_is_gone_for_a_moment_keeps_the_library()
    {
        WriteApps(new { name = "Hades", uuid = "C5E1" });
        await _http.SendAsync(Authed("/v1/library"));
        File.Delete(Path.Combine(_config, "apps.json"));

        var body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, body.GetProperty("problem").ValueKind);
        Assert.Equal(1, body.GetProperty("games").GetArrayLength());

        // Gone for good: say so.
        _time.Advance(AppLibrary.MissingHold);
        body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("apps_unreadable", body.GetProperty("problem").GetString());

        WriteApps(new { name = "Hades", uuid = "C5E1" });
        body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("games").GetArrayLength());
    }

    [Fact]
    public async Task Box_art_that_arrives_or_changes_later_is_picked_up()
    {
        // Playnite's sync can list a game before it has written its box art, and replaces art without touching the list.
        var art = Path.Combine(_dir, "hades.png");
        WriteApps(new Dictionary<string, object> { ["name"] = "Hades", ["uuid"] = "C5E1", ["image-path"] = art });
        Assert.Null(await CoverAsync());

        File.WriteAllBytes(art, Png(7));
        _time.Advance(AppLibrary.ArtCheckInterval);
        Assert.Equal(Sha(Png(7)), await CoverAsync());

        File.WriteAllBytes(art, [.. Png(8), 9]);
        // Asking for the old art notices at once that the file is a different one now.
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Authed($"/v1/library/covers/{Sha(Png(7))}"))).StatusCode);
        Assert.Equal(Sha([.. Png(8), 9]), await CoverAsync());

        async Task<string?> CoverAsync()
        {
            var body = await (await _http.SendAsync(Authed("/v1/library"))).Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("games")[0].GetProperty("cover").GetString();
        }
    }

    [Fact]
    public async Task Removing_a_handheld_ends_its_events()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await _http.SendAsync(Authed("/v1/events"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        await NextEventAsync(reader, cts.Token);

        // Another change to the settings leaves it connected.
        _settings.Update(s => s with { AutoSleep = s.AutoSleep with { IdleMinutes = 30 } });
        _app.Services.GetRequiredService<PcSupervisor>().Stream.Apply(ApolloEvent.Start, new StreamGame("C5E1", "Hades"), "Pocket Max");
        Assert.Equal("stream", (await NextEventAsync(reader, cts.Token)).Name);

        _pairing.Revoke(_settings.Current.Devices[0].Id);
        await Assert.ThrowsAsync<EndOfStreamException>(() => NextEventAsync(reader, cts.Token));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Authed("/v1/events"))).StatusCode);
    }

    [Fact]
    public async Task Status_carries_the_library_revision()
    {
        WriteApps(new { name = "Hades", uuid = "C5E1" });
        var library = await _app.Services.GetRequiredService<AppLibrary>().RefreshAsync(default);
        var status = await (await _http.SendAsync(Authed("/v1/status"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(library.Revision, status.GetProperty("library").GetProperty("revision").GetString());
        Assert.Equal(1, status.GetProperty("library").GetProperty("games").GetInt32());
    }

    [Fact]
    public async Task Events_push_hello_then_stream_and_library_changes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await _http.SendAsync(Authed("/v1/events"), HttpCompletionOption.ResponseHeadersRead, cts.Token);
        response.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));

        var hello = await NextEventAsync(reader, cts.Token);
        Assert.Equal("hello", hello.Name);
        Assert.Equal(1, hello.Data.GetProperty("schema").GetInt32());

        _app.Services.GetRequiredService<PcSupervisor>().Stream.Apply(ApolloEvent.Start, new StreamGame("C5E1", "Hades"), "Pocket Max");
        var stream = await NextEventAsync(reader, cts.Token);
        Assert.Equal("stream", stream.Name);
        Assert.True(stream.Data.GetProperty("active").GetBoolean());
        Assert.Equal("Hades", stream.Data.GetProperty("game").GetProperty("name").GetString());

        WriteApps(new { name = "Hades", uuid = "C5E1" });
        var library = await _app.Services.GetRequiredService<AppLibrary>().RefreshAsync(default);
        var changed = await NextEventAsync(reader, cts.Token);
        Assert.Equal("library", changed.Name);
        Assert.Equal(library.Revision, changed.Data.GetProperty("revision").GetString());
        Assert.Equal(1, changed.Data.GetProperty("games").GetInt32());

        _app.Services.GetRequiredService<PcSupervisor>().Stream.Apply(ApolloEvent.Stop, null, null);
        var stopped = await NextEventAsync(reader, cts.Token);
        Assert.False(stopped.Data.GetProperty("active").GetBoolean());
        Assert.Equal(JsonValueKind.Null, stopped.Data.GetProperty("game").ValueKind);
    }

    [Fact]
    public async Task Events_allow_a_bounded_number_of_listeners()
    {
        var hub = _app.Services.GetRequiredService<EventHub>();
        var held = Enumerable.Range(0, EventHub.MaxListeners).Select(_ => hub.Subscribe()).ToList();
        Assert.All(held, Assert.NotNull);
        var response = await _http.SendAsync(Authed("/v1/events"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        held.ForEach(l => l!.Dispose());
        Assert.Equal(0, hub.Listeners);
    }

    private static async Task<(string Name, JsonElement Data)> NextEventAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string? name = null, data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken) ?? throw new EndOfStreamException();
            if (line.Length == 0)
            {
                if (name is not null && data is not null) return (name, JsonDocument.Parse(data).RootElement.Clone());
                continue;
            }
            if (line.StartsWith("event: ")) name = line[7..];
            else if (line.StartsWith("data: ")) data = line[6..];
        }
    }
}
