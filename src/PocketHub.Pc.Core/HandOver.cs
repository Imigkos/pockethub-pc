using System.Net;
using System.Net.NetworkInformation;

namespace PocketHub.Pc;

/// <summary>
/// Two copies of the app share one PC: one without a window from boot until someone signs in to Windows, then the tray
/// app. The tray app asks the first one to quit and waits for its port before it reads the settings and listens itself.
/// The same secret as the Apollo hook proves the caller can read this user's settings.
/// </summary>
public static class HandOver
{
    public const string Route = "/local/hand-over";
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan QuitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Asks a copy that started before sign-in to quit, and waits until its port is free. False when there is no such
    /// copy (nothing listens, or whatever does isn't one) or it didn't quit in time.
    /// </summary>
    public static async Task<bool> TakeOverAsync(PcSettings settings)
    {
        // Looked up rather than tried: connecting to a closed port takes Windows two seconds.
        if (string.IsNullOrEmpty(settings.HookSecret) || !IsListening(settings.Port)) return false;
        try
        {
            using var http = new HttpClient { Timeout = AskTimeout };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{settings.Port}{Route}");
            request.Headers.Add(PcApi.HookHeader, settings.HookSecret);
            using var response = await http.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Accepted) return false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
        var deadline = Environment.TickCount64 + (long)QuitTimeout.TotalMilliseconds;
        while (IsListening(settings.Port))
        {
            if (Environment.TickCount64 > deadline) return false;
            await Task.Delay(50);
        }
        return true;
    }

    public static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);
}
