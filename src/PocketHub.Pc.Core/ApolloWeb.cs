using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace PocketHub.Pc;

/// <summary>The display a launched game should start on: the handheld's stream size, so the stream needs no resize.</summary>
public sealed record LaunchDisplay(int Width, int Height, int Fps, bool Hdr)
{
    /// <summary>Null when the numbers can't be a real stream mode; Apollo then uses its fallback mode.</summary>
    public static LaunchDisplay? From(int? width, int? height, int? fps, bool? hdr)
    {
        if (width is not (>= 320 and <= 7680) || height is not (>= 240 and <= 4320)) return null;
        var rate = fps is >= 10 and <= 480 ? fps.Value : 60;
        return new LaunchDisplay(width.Value, height.Value, rate, hdr ?? false);
    }

    /// <summary>The query Apollo's web launch reads, like a Moonlight launch: mode=WxHxFPS, virtual display on.</summary>
    public string Query() => string.Create(CultureInfo.InvariantCulture,
        $"mode={Width}x{Height}x{Fps}&virtualDisplay=1&hdrMode={(Hdr ? 1 : 0)}");
}

public enum ApolloCallOutcome
{
    Ok,
    /// <summary>No Apollo web login is saved in PocketHub PC.</summary>
    NoLogin,
    /// <summary>Apollo refused the saved login.</summary>
    LoginRejected,
    /// <summary>Apollo answered with an error, in <see cref="ApolloCallResult.Message"/>.</summary>
    Refused,
    /// <summary>Apollo's web server didn't answer.</summary>
    Unreachable,
}

public sealed record ApolloCallResult(ApolloCallOutcome Outcome, string? Message = null)
{
    public bool Ok => Outcome == ApolloCallOutcome.Ok;
    public static readonly ApolloCallResult Success = new(ApolloCallOutcome.Ok);
}

/// <summary>Starts and closes apps through Apollo itself, so Apollo knows what runs and a stream resumes it.</summary>
public interface IApolloControl
{
    Task<ApolloCallResult> LaunchAsync(string uuid, LaunchDisplay? display, CancellationToken cancellationToken);
    Task<ApolloCallResult> CloseAsync(CancellationToken cancellationToken);
}

public sealed record ApolloWebLogin(string User, string Password);

/// <summary>
/// Apollo's web API on this PC (https://127.0.0.1:47990): POST /api/apps/launch and /api/apps/close, after
/// POST /api/login. Apollo keeps one web session at a time, so the login is reused until Apollo refuses it;
/// signing in to Apollo's web page in a browser ends PocketHub's session and the next call signs in again.
/// </summary>
public sealed class ApolloWebClient : IApolloControl, IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);
    private readonly HttpClient _http;
    private readonly Func<string> _baseUrl;
    private readonly Func<ApolloWebLogin?> _login;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _authCookie;

    /// <param name="baseUrl">Apollo's web address, normally https://127.0.0.1:47990.</param>
    /// <param name="login">The saved Apollo web login, or null when none is saved.</param>
    /// <param name="handler">For tests; the app uses a handler that trusts Apollo's self-signed certificate on loopback only.</param>
    public ApolloWebClient(Func<string> baseUrl, Func<ApolloWebLogin?> login, HttpMessageHandler? handler = null)
    {
        _baseUrl = baseUrl;
        _login = login;
        _http = handler is null ? new HttpClient(LoopbackHandler()) : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = CallTimeout;
    }

    /// <summary>Apollo's certificate is self-signed. It is accepted only when talking to this PC itself.</summary>
    public static HttpMessageHandler LoopbackHandler() => new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        },
        ConnectCallback = async (context, token) =>
        {
            // Only loopback: the relaxed certificate check above must never apply to another machine.
            var host = context.DnsEndPoint.Host;
            if (!IPAddress.TryParse(host, out var ip) && host != "localhost") throw new HttpRequestException("Apollo's web address must be on this PC");
            var addresses = ip is not null ? [ip] : await Dns.GetHostAddressesAsync(host, token);
            var target = addresses.FirstOrDefault(IPAddress.IsLoopback) ?? throw new HttpRequestException("Apollo's web address must be on this PC");
            var socket = new System.Net.Sockets.Socket(target.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, context.DnsEndPoint.Port), token);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    public Task<ApolloCallResult> LaunchAsync(string uuid, LaunchDisplay? display, CancellationToken cancellationToken)
    {
        var query = display is null ? "" : "?" + display.Query();
        return CallAsync("/api/apps/launch" + query, new { uuid }, cancellationToken);
    }

    public Task<ApolloCallResult> CloseAsync(CancellationToken cancellationToken) =>
        CallAsync("/api/apps/close", new { }, cancellationToken);

    /// <summary>Signs in with [login] and forgets it again; for the window's Test button.</summary>
    public async Task<ApolloCallResult> TestLoginAsync(ApolloWebLogin login, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await SignInAsync(login, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ApolloCallResult> CallAsync(string path, object body, CancellationToken cancellationToken)
    {
        if (_login() is not { } login) return new(ApolloCallOutcome.NoLogin, "Save Apollo's web login in PocketHub PC first.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_authCookie is null)
            {
                var signIn = await SignInAsync(login, cancellationToken);
                if (!signIn.Ok) return signIn;
            }
            var result = await PostAsync(path, body, cancellationToken);
            if (result.Outcome != ApolloCallOutcome.LoginRejected) return result;
            // Someone signed in to Apollo's web page since: sign in again, once.
            var again = await SignInAsync(login, cancellationToken);
            return again.Ok ? await PostAsync(path, body, cancellationToken) : again;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ApolloCallResult> SignInAsync(ApolloWebLogin login, CancellationToken cancellationToken)
    {
        _authCookie = null;
        try
        {
            using var response = await _http.PostAsJsonAsync(Url("/api/login"), new { username = login.User, password = login.Password }, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return new(ApolloCallOutcome.LoginRejected, "Apollo refused the saved web login. Check the user name and password in PocketHub PC.");
            if (!response.IsSuccessStatusCode)
                return new(ApolloCallOutcome.Refused, $"Apollo's sign-in answered HTTP {(int)response.StatusCode}.");
            _authCookie = AuthCookie(response);
            return _authCookie is null
                ? new(ApolloCallOutcome.Refused, "Apollo's sign-in answered without a session.")
                : ApolloCallResult.Success;
        }
        catch (Exception e) when ((e is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            return new(ApolloCallOutcome.Unreachable, "Apollo's web server on this PC isn't answering.");
        }
    }

    private async Task<ApolloCallResult> PostAsync(string path, object body, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url(path)) { Content = JsonContent.Create(body) };
            request.Headers.TryAddWithoutValidation("Cookie", _authCookie);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized || IsLoginRedirect(response))
            {
                _authCookie = null;
                return new(ApolloCallOutcome.LoginRejected, "Apollo refused the saved web login. Check the user name and password in PocketHub PC.");
            }
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode) return ApolloCallResult.Success;
            return new(ApolloCallOutcome.Refused, ErrorText(text) ?? $"Apollo answered HTTP {(int)response.StatusCode}.");
        }
        catch (Exception e) when ((e is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            return new(ApolloCallOutcome.Unreachable, "Apollo's web server on this PC isn't answering.");
        }
    }

    private static bool IsLoginRedirect(HttpResponseMessage response) =>
        (int)response.StatusCode is >= 300 and < 400
        && response.Headers.Location?.OriginalString.Contains("login", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>"auth=..." from Apollo's Set-Cookie, ready to send back; null when there is none.</summary>
    internal static string? AuthCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;
        foreach (var value in values)
        {
            var pair = value.Split(';', 2)[0].Trim();
            if (pair.StartsWith("auth=", StringComparison.Ordinal) && pair.Length > 5) return pair;
        }
        return null;
    }

    /// <summary>Apollo's own words from {"status":false,"error":"..."}.</summary>
    internal static string? ErrorText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                var text = error.GetString()?.Trim();
                return string.IsNullOrEmpty(text) ? null : text.Length > 200 ? text[..200] : text;
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private string Url(string path) => _baseUrl().TrimEnd('/') + path;

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
