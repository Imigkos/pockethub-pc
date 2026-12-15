using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PocketHub.Pc.Tests;

internal sealed class FakeBridge : HttpMessageHandler
{
    public byte[] File = Encoding.UTF8.GetBytes("MZ new PocketHub PC");
    public HttpStatusCode Status = HttpStatusCode.OK;
    public object? Latest;
    public List<HttpRequestMessage> Requests { get; } = [];

    public string Sha => Convert.ToHexString(SHA256.HashData(File)).ToLowerInvariant();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (Status != HttpStatusCode.OK)
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent("{\"error\":\"nope\"}") });
        var path = request.RequestUri!.AbsolutePath;
        HttpContent content = path switch
        {
            "/v1/pc-update/latest" => new StringContent(JsonSerializer.Serialize(Latest ?? new
            {
                version = "0.1.9", tag = "pc-v0.1.9", notes = "Fixes", size = File.Length, sha256 = Sha,
            })),
            "/v1/pc-update/download" => new ByteArrayContent(File),
            _ => throw new InvalidOperationException(path),
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

public sealed class UpdateTests : IDisposable
{
    private static readonly UpdateSettings Settings = new() { BridgeUrl = "http://100.96.25.125:8092", ReadToken = "token" };
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeBridge _bridge = new();
    private readonly UpdateClient _client;

    public UpdateTests() => _client = new UpdateClient(new HttpClient(_bridge));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Checks_the_bridge_with_the_read_token()
    {
        var info = await _client.CheckAsync(Settings);
        Assert.Equal("0.1.9", info.Version);
        Assert.True(info.IsNewerThan("0.1.8"));
        Assert.False(info.IsNewerThan("0.1.9"));
        Assert.False(info.IsNewerThan("0.1.10"));
        var request = Assert.Single(_bridge.Requests);
        Assert.Equal("http://100.96.25.125:8092/v1/pc-update/latest", request.RequestUri!.ToString());
        Assert.Equal("Bearer token", request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Downloads_and_verifies_the_file()
    {
        var info = await _client.CheckAsync(Settings);
        var path = Path.Combine(_dir, "new.exe");
        await _client.DownloadAsync(Settings, info, path);
        Assert.Equal(_bridge.File, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Throws_away_a_file_with_the_wrong_hash()
    {
        var info = (await _client.CheckAsync(Settings)) with { Sha256 = new string('0', 64) };
        var path = Path.Combine(_dir, "new.exe");
        var error = await Assert.ThrowsAsync<UpdateException>(() => _client.DownloadAsync(Settings, info, path));
        Assert.Contains("SHA-256", error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Throws_away_a_file_of_the_wrong_size()
    {
        var info = (await _client.CheckAsync(Settings)) with { Size = _bridge.File.Length - 1 };
        var path = Path.Combine(_dir, "new.exe");
        await Assert.ThrowsAsync<UpdateException>(() => _client.DownloadAsync(Settings, info, path));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("http://8.8.8.8:8092")]
    [InlineData("ftp://192.168.1.2")]
    [InlineData("http://user:pass@192.168.1.2:8092")]
    [InlineData("http://192.168.1.2:8092/?x=1")]
    [InlineData("not a url")]
    public async Task Refuses_public_or_odd_bridge_addresses(string url)
    {
        await Assert.ThrowsAsync<UpdateException>(() => UpdateClient.ValidateBridgeAsync(url));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "read token")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "PC_UPDATE_GITHUB_TOKEN")]
    [InlineData(HttpStatusCode.NotFound, "too old")]
    public async Task Explains_bridge_errors(HttpStatusCode status, string expected)
    {
        _bridge.Status = status;
        var error = await Assert.ThrowsAsync<UpdateException>(() => _client.CheckAsync(Settings));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task Refuses_a_malformed_description()
    {
        _bridge.Latest = new { version = "new", tag = "x", notes = "", size = 10, sha256 = "abc" };
        await Assert.ThrowsAsync<UpdateException>(() => _client.CheckAsync(Settings));
    }
}
