using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PocketHub.Pc;

/// <summary>Where updates come from: the PocketHub bridge on hserver, with its read token.</summary>
public sealed record UpdateSettings
{
    public string BridgeUrl { get; init; } = "";
    public string ReadToken { get; init; } = "";

    public bool IsConfigured => BridgeUrl.Length > 0 && ReadToken.Length > 0;
}

/// <summary>The newest release as the bridge describes it.</summary>
public sealed record UpdateInfo(string Version, string Tag, string Notes, long Size, string Sha256)
{
    public bool IsNewerThan(string installed) =>
        System.Version.TryParse(Version, out var offered) && System.Version.TryParse(installed, out var current) && offered > current;
}

public sealed class UpdateException(string message) : Exception(message);

/// <summary>
/// Checks for and downloads PocketHub PC updates through hserver's bridge (GET /v1/pc-update/latest and /download).
/// The bridge must be on a LAN or Tailscale address, and a download is kept only if its size and SHA-256 match.
/// </summary>
public sealed partial class UpdateClient
{
    public const long MaxBytes = 256L * 1024 * 1024;
    private readonly HttpClient _http;

    public UpdateClient(HttpClient http) => _http = http;

    /// <summary>Checks a bridge address: http(s), no credentials or query, and a private IP or a name that resolves to one.</summary>
    public static async Task<Uri> ValidateBridgeAsync(string url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new UpdateException("Enter the bridge address like http://100.96.25.125:8092");

        IPAddress[] addresses;
        if (IPAddress.TryParse(uri.IdnHost, out var literal)) addresses = [literal];
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(uri.IdnHost, cancellationToken);
            }
            catch (System.Net.Sockets.SocketException)
            {
                throw new UpdateException($"Can't find {uri.Host}.");
            }
        }
        if (addresses.Length == 0 || !addresses.All(NetworkPolicy.IsAllowed))
            throw new UpdateException("The bridge must be on your LAN or Tailscale.");
        return uri;
    }

    public async Task<UpdateInfo> CheckAsync(UpdateSettings settings, CancellationToken cancellationToken = default)
    {
        var bridge = await ValidateBridgeAsync(settings.BridgeUrl, cancellationToken);
        using var request = Request(bridge, "/v1/pc-update/latest", settings.ReadToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, timeout.Token);
        }
        catch (Exception e) when ((e is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException("Can't reach hserver's bridge. Is it running, and is Tailscale on?");
        }
        using (response)
        {
            await ThrowOnErrorAsync(response, timeout.Token);
            var info = await response.Content.ReadFromJsonAsync<UpdateInfo>(cancellationToken: timeout.Token)
                ?? throw new UpdateException("The bridge sent an empty answer.");
            if (!System.Version.TryParse(info.Version, out _) || !Sha256Pattern().IsMatch(info.Sha256 ?? "")
                || info.Size < 1 || info.Size > MaxBytes)
                throw new UpdateException("The bridge described the update wrongly.");
            return info with { Notes = info.Notes ?? "", Tag = info.Tag ?? "" };
        }
    }

    /// <summary>Downloads the update to <paramref name="destination"/> and checks it. Deletes the file if it doesn't match.</summary>
    public async Task DownloadAsync(UpdateSettings settings, UpdateInfo info, string destination, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var bridge = await ValidateBridgeAsync(settings.BridgeUrl, cancellationToken);
        using var request = Request(bridge, "/v1/pc-update/download", settings.ReadToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await ThrowOnErrorAsync(response, timeout.Token);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var body = await response.Content.ReadAsStreamAsync(timeout.Token))
            {
                var buffer = new byte[81920];
                int read;
                var lastPercent = -1;
                while ((read = await body.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    total += read;
                    if (total > info.Size) throw new UpdateException("The download is larger than announced.");
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    // One report per whole percent: a report per chunk floods the window with a thousand repaints.
                    var percent = (int)(total * 100 / info.Size);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(percent / 100.0);
                    }
                }
            }
            if (total != info.Size) throw new UpdateException("The download was cut short.");
            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (hash != info.Sha256) throw new UpdateException("The download doesn't match its SHA-256, so it was thrown away.");
        }
        catch (Exception e)
        {
            TryDelete(destination);
            if (e is UpdateException || (e is OperationCanceledException && cancellationToken.IsCancellationRequested)) throw;
            if (e is HttpRequestException or IOException or OperationCanceledException)
                throw new UpdateException("The download failed. Try again.");
            throw;
        }
    }

    private static HttpRequestMessage Request(Uri bridge, string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(bridge, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task ThrowOnErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = "";
        try
        {
            var error = await response.Content.ReadFromJsonAsync<BridgeError>(cancellationToken: cancellationToken);
            detail = error?.Error ?? "";
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException)
        {
        }
        throw new UpdateException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "hserver refused the read token.",
            HttpStatusCode.NotFound => "hserver's bridge is too old for PC updates. Update the bridge.",
            HttpStatusCode.ServiceUnavailable => "hserver's bridge needs updating for token-free PC updates (or set PC_UPDATE_GITHUB_TOKEN there).",
            _ => detail.Length > 0 ? $"hserver: {detail}" : $"hserver answered HTTP {(int)response.StatusCode}.",
        });
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record BridgeError(string? Error);

    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex Sha256Pattern();
}
