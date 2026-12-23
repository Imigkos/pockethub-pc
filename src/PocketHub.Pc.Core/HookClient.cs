using System.Net.Http.Json;

namespace PocketHub.Pc;

/// <summary>
/// The command Apollo runs around each stream (<c>PocketHubPc.exe --apollo-hook start</c>). It forwards the event
/// to the running tray app and always exits quickly with success: a failing prep command would stop Apollo
/// from launching the game. An event the app doesn't take (it is restarting or updating) is kept for it in a file.
/// </summary>
public static class HookClient
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public static async Task<bool> SendAsync(PcSettings settings, string? eventName, Func<string, string?> env, HttpMessageHandler? handler = null,
        StreamStateFile? missed = null, IApolloProcesses? processes = null)
    {
        if (!StreamTracker.TryParseEvent(eventName, out var ev) || string.IsNullOrEmpty(settings.HookSecret)) return false;
        var at = DateTimeOffset.UtcNow;
        var uuid = env("APOLLO_APP_UUID");
        var name = env("APOLLO_APP_NAME") ?? env("SUNSHINE_APP_NAME");
        var client = env("APOLLO_CLIENT_NAME");
        try
        {
            using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = Timeout;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{settings.Port}/local/apollo-event")
            {
                Content = JsonContent.Create(new ApolloHookEvent(
                    ev.ToString().ToLowerInvariant(),
                    uuid,
                    name,
                    client)),
            };
            request.Headers.Add(PcApi.HookHeader, settings.HookSecret);
            using var response = await http.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            var game = string.IsNullOrWhiteSpace(uuid) && string.IsNullOrWhiteSpace(name) ? null
                : new StreamGame(string.IsNullOrWhiteSpace(uuid) ? null : uuid.Trim(), name?.Trim() ?? "");
            missed?.AddMissed(new MissedEvent(ev, game, string.IsNullOrWhiteSpace(client) ? null : client.Trim(), at, processes?.Running() ?? []));
            return false;
        }
    }
}
