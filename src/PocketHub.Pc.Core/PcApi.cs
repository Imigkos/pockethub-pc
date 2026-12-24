using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PocketHub.Pc;

/// <summary>
/// Everything the HTTP host needs from the platform. HandOver is set only in the copy that runs before anyone signed in
/// to Windows: it is called when the tray app wants to take over.
/// </summary>
public sealed record PcPlatform(
    IApolloProbe Probe,
    IApolloService Apollo,
    IPowerControl Power,
    IUserActivity Activity,
    TimeProvider Time,
    IApolloFiles? Files = null,
    IApolloControl? ApolloControl = null,
    IGameProcesses? GameProcesses = null,
    IApolloProcesses? ApolloProcesses = null,
    StreamStateFile? StreamState = null,
    Func<IReadOnlyDictionary<string, long>>? ReceivedBytes = null,
    ITailscale? Tailscale = null,
    Action? HandOver = null);

public static class PcApi
{
    /// <summary>Where the Playnite library is kept, next to settings.json.</summary>
    public const string PlayniteFile = "playnite-library.json";
    public const string HookHeader = "X-PocketHub-Hook";
    /// <summary>A comment line on /v1/events this often keeps NAT and Wi-Fi power saving from dropping the connection.</summary>
    public static readonly TimeSpan EventPingInterval = TimeSpan.FromSeconds(20);
    public static readonly string Version =
        typeof(PcApi).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>
    /// Builds the web host. <paramref name="listenAddress"/> is the interface to bind (IPv6Any in the app, which also
    /// takes IPv4; loopback in tests). Ports come from settings unless overridden.
    /// </summary>
    public static WebApplication Build(
        SettingsStore settings,
        Pairing pairing,
        PcPlatform platform,
        IPAddress listenAddress,
        Action<ILoggingBuilder>? logging = null,
        int? portOverride = null,
        int? solPortOverride = null,
        bool runChecks = true)
    {
        var current = settings.Current;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        // Quitting, updating and restarting as administrator wait for this; an open event stream ends on its own.
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
        logging?.Invoke(builder.Logging);

        var mainPort = portOverride ?? current.Port;
        var solPort = current.SolCompat.Enabled ? solPortOverride ?? current.SolCompat.Port : (int?)null;
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 16 * 1024;
            k.Listen(listenAddress, mainPort);
            if (solPort is { } p) k.Listen(listenAddress, p);
        });

        builder.Services.Configure<JsonOptions>(o =>
        {
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.SnakeCaseLower));
        });
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(pairing);
        builder.Services.AddSingleton(platform);
        builder.Services.AddSingleton(platform.Time);
        builder.Services.AddSingleton(platform.Probe);
        builder.Services.AddSingleton(platform.Apollo);
        builder.Services.AddSingleton(platform.Power);
        builder.Services.AddSingleton(platform.Activity);
        builder.Services.AddSingleton(new StreamTracker(platform.Time, platform.ApolloProcesses, platform.StreamState));
        if (platform.ReceivedBytes is { } received) builder.Services.AddSingleton(new DownloadMonitor(platform.Time, received));
        builder.Services.AddSingleton<ApolloWatchdog>();
        builder.Services.AddSingleton<PcSupervisor>();
        builder.Services.AddSingleton(sp => new AppLibrary(platform.Files, platform.Time, sp.GetRequiredService<ILogger<AppLibrary>>(), sp.GetRequiredService<PlayniteStore>()));
        builder.Services.AddSingleton(sp => new PlayniteStore(
            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings.Path))!, PlayniteFile), platform.Time,
            sp.GetRequiredService<ILogger<PlayniteStore>>(), platform.GameProcesses));
        builder.Services.AddSingleton<EventHub>();
        builder.Services.AddSingleton(sp => new GameControl(
            sp.GetRequiredService<StreamTracker>(), platform.Time, sp.GetRequiredService<ILogger<GameControl>>(),
            platform.ApolloControl, platform.GameProcesses, sp.GetRequiredService<PlayniteStore>(), sp.GetRequiredService<AppLibrary>(),
            signedIn: platform.HandOver is null));
        // Tests drive the checks by hand through PcSupervisor.TickAsync, AppLibrary.RefreshAsync and GameControl.Tick instead of the timers.
        if (runChecks)
        {
            builder.Services.AddHostedService(sp => sp.GetRequiredService<PcSupervisor>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<AppLibrary>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<GameControl>());
        }

        var app = builder.Build();
        // Created now so it hears every stream and library change from the start.
        app.Services.GetRequiredService<EventHub>();
        // Before the first answer: the stream may have ended while this app was restarting.
        app.Services.GetRequiredService<StreamTracker>().CatchUp();

        // Private networks only, on every port. Each port serves only its own routes.
        app.Use(async (context, next) =>
        {
            var remote = context.Connection.RemoteIpAddress;
            if (!NetworkPolicy.IsAllowed(remote))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var path = context.Request.Path;
            var isSolPort = solPort is not null && context.Connection.LocalPort != mainPort;
            var isSolRoute = path.Equals("/sleep", StringComparison.OrdinalIgnoreCase);
            if (isSolPort != isSolRoute)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (path.StartsWithSegments("/local") && !NetworkPolicy.IsLoopback(remote))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context);
        });

        MapRoutes(app);
        ConnectionCheck.Map(app);
        if (platform.HandOver is { } handOver)
        {
            app.MapPost(HandOver.Route, (HttpContext context, SettingsStore store) =>
            {
                if (!FromThisUser(context, store)) return Results.StatusCode(StatusCodes.Status401Unauthorized);
                // After the answer is out, so stopping the server can't cut it off.
                context.Response.OnCompleted(() =>
                {
                    handOver();
                    return Task.CompletedTask;
                });
                return Results.StatusCode(StatusCodes.Status202Accepted);
            });
        }
        return app;
    }

    private static void MapRoutes(WebApplication app)
    {
        app.MapGet("/v1/health", () => Results.Json(new { service = "pockethub-pc", version = Version, ready = true }));

        app.MapPost("/v1/pair", (PairRequest? body, Pairing pairing) =>
        {
            var result = pairing.TryPair(body?.Code, body?.DeviceName);
            return result.Outcome switch
            {
                PairOutcome.Paired => Results.Json(new PairResponse(result.Token!, result.Device!.Id, Environment.MachineName)),
                PairOutcome.NotOpen => Error(StatusCodes.Status409Conflict, "pairing_closed", "Click Pair a handheld in PocketHub PC first."),
                _ => Error(StatusCodes.Status401Unauthorized, "wrong_code", "That code is not right."),
            };
        });

        // The handheld forgets this PC: remove its own pairing, so the PC's list matches. Only the caller's token is revoked.
        app.MapDelete("/v1/pair", (HttpContext context, Pairing pairing) =>
        {
            var device = pairing.Authenticate(BearerToken(context));
            if (device is null) return Error(StatusCodes.Status401Unauthorized, "unauthorized", "Pair this handheld with the PC first.");
            pairing.Unpair(device);
            return Results.NoContent();
        });

        app.MapGet("/v1/status", (HttpContext context, Pairing pairing, PcSupervisor supervisor, IUserActivity activity, SettingsStore settings, TimeProvider time, AppLibrary library, GameControl games, PlayniteStore playnite) =>
            Authorized(context, pairing) ?? Results.Json(StatusResponse.Build(supervisor, activity, settings.Current, time.GetUtcNow(), library.Current, games, playnite)));

        // The PC game library: Apollo's app list, which Playnite's Apollo sync fills. ETag is the revision.
        app.MapGet("/v1/library", async (HttpContext context, Pairing pairing, AppLibrary library) =>
        {
            if (Authorized(context, pairing) is { } denied) return denied;
            var snapshot = await library.RefreshAsync(context.RequestAborted);
            var etag = $"\"{snapshot.Revision}\"";
            context.Response.Headers.ETag = etag;
            context.Response.Headers.CacheControl = "no-cache";
            if (context.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Any(t => t.Trim() == etag)))
                return Results.StatusCode(StatusCodes.Status304NotModified);
            return Results.Json(new LibraryResponse(1, snapshot.Revision, "apollo", snapshot.Problem, snapshot.Games));
        });

        app.MapGet("/v1/library/covers/{sha256}", async (string sha256, HttpContext context, Pairing pairing, AppLibrary library) =>
        {
            if (Authorized(context, pairing) is { } denied) return denied;
            if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)) return Results.NotFound();
            var cover = await library.ReadCoverAsync(sha256, context.RequestAborted);
            if (cover is null) return Results.NotFound();
            context.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.Bytes(cover.Bytes, cover.ContentType);
        });

        // Server-sent events: "hello" with the full status first, then "stream" and "library" as they happen.
        app.MapGet("/v1/events", async (HttpContext context, Pairing pairing, EventHub hub, PcSupervisor supervisor,
            IUserActivity activity, SettingsStore settings, TimeProvider time, AppLibrary library, GameControl games, PlayniteStore playnite, IHostApplicationLifetime lifetime) =>
        {
            if (Authorized(context, pairing) is { } denied)
            {
                await denied.ExecuteAsync(context);
                return;
            }
            using var listener = hub.Subscribe();
            if (listener is null)
            {
                await Error(StatusCodes.Status503ServiceUnavailable, "too_many_listeners", "Too many handhelds are listening.").ExecuteAsync(context);
                return;
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
            // Removing the handheld in the window ends its line too; its next try is told to pair again.
            var token = BearerToken(context);
            void StopWhenRemoved(PcSettings _)
            {
                if (pairing.Authenticate(token) is not null) return;
                try
                {
                    stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The line ended in the same moment.
                }
            }
            settings.Changed += StopWhenRemoved;
            var json = context.RequestServices.GetRequiredService<Microsoft.Extensions.Options.IOptions<JsonOptions>>().Value.SerializerOptions;
            context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            async Task Send(string text)
            {
                await context.Response.WriteAsync(text, stop.Token);
                await context.Response.Body.FlushAsync(stop.Token);
            }
            string Frame(PcEvent ev) => $"event: {ev.Name}\ndata: {System.Text.Json.JsonSerializer.Serialize(ev.Data, ev.Data.GetType(), json)}\n\n";

            try
            {
                var hello = StatusResponse.Build(supervisor, activity, settings.Current, time.GetUtcNow(), library.Current, games, playnite);
                await Send($"retry: 5000\n{Frame(new PcEvent("hello", hello))}");
                while (!stop.IsCancellationRequested)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    wait.CancelAfter(EventPingInterval);
                    try
                    {
                        while (await listener.Reader.WaitToReadAsync(wait.Token))
                            while (listener.Reader.TryRead(out var ev)) await Send(Frame(ev));
                        return;
                    }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                    {
                        await Send(": ping\n\n");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The handheld went away or the app is closing.
            }
            catch (IOException)
            {
                // Connection dropped mid-write.
            }
            finally
            {
                settings.Changed -= StopWhenRemoved;
            }
        });

        // One-tap launch: Apollo starts the game now, at the handheld's stream size; the stream that follows resumes it.
        app.MapPost("/v1/games/launch", async (HttpContext context, LaunchRequest? body, Pairing pairing, GameControl games) =>
        {
            if (Authorized(context, pairing) is { } denied) return denied;
            var uuid = Blank(body?.Uuid);
            if (uuid is null || uuid.Length > 64) return Error(StatusCodes.Status400BadRequest, "bad_request", "Say which game to start (its Apollo app UUID).");
            var display = LaunchDisplay.From(body!.Width, body.Height, body.Fps, body.Hdr);
            var result = await games.LaunchAsync(uuid, display, body.Replace ?? false, context.RequestAborted);
            return result.Outcome switch
            {
                LaunchOutcome.Started => Results.Json(new { accepted = true, state = LaunchPhase.Starting }, statusCode: StatusCodes.Status202Accepted),
                LaunchOutcome.AlreadyRunning => Results.Json(new { accepted = true, state = LaunchPhase.Ready, alreadyRunning = true }),
                LaunchOutcome.OtherGameRunning => Results.Json(new { error = "game_running", message = result.Message, running = result.Running }, statusCode: StatusCodes.Status409Conflict),
                LaunchOutcome.SignInNeeded => Error(StatusCodes.Status409Conflict, "sign_in_needed", result.Message ?? "Sign in to Windows on the PC first."),
                LaunchOutcome.ApolloLoginMissing => Error(StatusCodes.Status409Conflict, "apollo_login_missing", result.Message ?? "Save Apollo's web login in PocketHub PC first."),
                LaunchOutcome.ApolloLoginRejected => Error(StatusCodes.Status409Conflict, "apollo_login_rejected", result.Message ?? "Apollo refused the saved web login."),
                LaunchOutcome.ApolloUnreachable => Error(StatusCodes.Status503ServiceUnavailable, "apollo_unreachable", result.Message ?? "Apollo isn't answering."),
                LaunchOutcome.NotAvailable => Error(StatusCodes.Status501NotImplemented, "not_available", result.Message ?? "This PC can't start games."),
                _ => Error(StatusCodes.Status502BadGateway, "apollo_refused", result.Message ?? "Apollo couldn't start the game."),
            };
        });

        // Force close a frozen game: ends the game's process and tells Apollo to close the app.
        app.MapPost("/v1/games/kill", async (HttpContext context, Pairing pairing, GameControl games) =>
        {
            if (Authorized(context, pairing) is { } denied) return denied;
            var result = await games.KillAsync(context.RequestAborted);
            var process = result.Process is { } p ? new { name = p.Name, pid = p.Pid } : null;
            return result.Outcome switch
            {
                KillOutcome.Killed or KillOutcome.ClosedByApollo => Results.Json(new { killed = result.Outcome == KillOutcome.Killed, apolloClosed = result.ApolloClosed, process, message = result.Message }),
                KillOutcome.NothingRunning => Error(StatusCodes.Status409Conflict, "nothing_running", result.Message ?? "Nothing is running on the PC."),
                _ => Error(StatusCodes.Status502BadGateway, "kill_failed", result.Message ?? "PocketHub couldn't close the game."),
            };
        });

        app.MapPost("/v1/sleep", (HttpContext context, Pairing pairing, PcSupervisor supervisor) =>
        {
            if (Authorized(context, pairing) is { } denied) return denied;
            supervisor.RequestSleep(SleepReason.Handheld);
            return Results.Json(new { accepted = true, delayMs = (int)PcSupervisor.SleepDelay.TotalMilliseconds }, statusCode: StatusCodes.Status202Accepted);
        });

        // Home's "Stop" next to "PC sleeps at hh:mm": calls off the idle sleep that follows the last stream.
        app.MapPost("/v1/sleep/cancel", (HttpContext context, Pairing pairing, PcSupervisor supervisor) =>
        {
            if (Authorized(context, pairing) is { } denied) return denied;
            return Results.Json(new { cancelled = supervisor.CancelIdleSleep(IdleSleepCanceller.Handheld) });
        });

        // UpSnap's Sleep-On-LAN call. Same contract as sol.exe: 200 with {"message": ...}.
        app.MapGet("/sleep", (HttpContext context, SettingsStore settings, PcSupervisor supervisor) =>
        {
            var sol = settings.Current.SolCompat;
            if (!BasicAuthMatches(context.Request, sol.User, sol.Password))
            {
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"PocketHub\"";
                return Results.Json(new { message = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
            }
            supervisor.RequestSleep(SleepReason.UpSnap);
            return Results.Json(new { message = "sleep" });
        });

        // Sent by the hook command Apollo runs on stream start, pause, resume and stop.
        app.MapPost("/local/apollo-event", (HttpContext context, ApolloHookEvent? body, SettingsStore settings, PcSupervisor supervisor) =>
        {
            if (!FromThisUser(context, settings)) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            if (body is null || !StreamTracker.TryParseEvent(body.Event, out var ev))
                return Error(StatusCodes.Status400BadRequest, "bad_event", "Unknown event.");

            var game = string.IsNullOrWhiteSpace(body.AppName) && string.IsNullOrWhiteSpace(body.AppUuid)
                ? null
                : new StreamGame(Blank(body.AppUuid), Blank(body.AppName) ?? "");
            supervisor.Stream.Apply(ev, game, Blank(body.Client));
            return Results.NoContent();
        });

        // Sent by the Playnite add-on: what runs, starts and installs. The answer asks for the library when it is news.
        app.MapPost("/local/playnite/activity", (HttpContext context, PlayniteActivity? body, SettingsStore settings, PlayniteStore playnite) =>
        {
            if (!FromThisUser(context, settings)) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            if (body is null) return Error(StatusCodes.Status400BadRequest, "bad_request", "No report.");
            return Results.Json(new PlayniteActivityReply { SendLibrary = playnite.Apply(body) });
        });

        app.MapPost("/local/playnite/library", async (HttpContext context, SettingsStore settings, PlayniteStore playnite) =>
        {
            if (!FromThisUser(context, settings)) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            // Thousands of games don't fit the limit every other route has.
            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = PlayniteStore.MaxLibraryBytes;
            PlayniteLibrary? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<PlayniteLibrary>(context.RequestAborted);
            }
            catch (System.Text.Json.JsonException)
            {
                body = null;
            }
            if (body?.Games is null) return Error(StatusCodes.Status400BadRequest, "bad_request", "No library.");
            playnite.Apply(body);
            return Results.NoContent();
        });
    }

    /// <summary>True when the caller could read this Windows user's settings, where the shared secret is.</summary>
    private static bool FromThisUser(HttpContext context, SettingsStore settings)
    {
        var secret = context.Request.Headers[HookHeader].ToString();
        return secret.Length > 0 && Secrets.FixedTimeEquals(secret, settings.Current.HookSecret);
    }

    internal static IResult? Authorized(HttpContext context, Pairing pairing)
    {
        return pairing.Authenticate(BearerToken(context)) is null
            ? Error(StatusCodes.Status401Unauthorized, "unauthorized", "Pair this handheld with the PC first.")
            : null;
    }

    private static string? BearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
    }

    private static bool BasicAuthMatches(HttpRequest request, string user, string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
        }
        catch (FormatException)
        {
            return false;
        }
        var expected = user + ":" + password;
        return Secrets.FixedTimeEquals(decoded, expected);
    }

    internal static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = code, message }, statusCode: status);

    private static string? Blank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }
}

public sealed record LaunchRequest(string? Uuid, int? Width, int? Height, int? Fps, bool? Hdr, bool? Replace);
public sealed record LibraryResponse(int Schema, string Revision, string Source, LibraryProblem? Problem, IReadOnlyList<LibraryGame> Games);
public sealed record PairRequest(string? Code, string? DeviceName);
public sealed record PairResponse(string Token, string DeviceId, string PcName);
public sealed record ApolloHookEvent(string? Event, string? AppUuid, string? AppName, string? Client);
