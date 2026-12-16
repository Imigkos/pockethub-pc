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

/// <summary>Everything the HTTP host needs from the platform.</summary>
public sealed record PcPlatform(
    IApolloProbe Probe,
    IApolloService Apollo,
    IPowerControl Power,
    IUserActivity Activity,
    TimeProvider Time,
    IApolloControl? ApolloControl = null,
    IGameProcesses? GameProcesses = null);

public static class PcApi
{
    public const string HookHeader = "X-PocketHub-Hook";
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
        builder.Services.AddSingleton(platform.Time);
        builder.Services.AddSingleton(platform.Probe);
        builder.Services.AddSingleton(platform.Apollo);
        builder.Services.AddSingleton(platform.Power);
        builder.Services.AddSingleton(platform.Activity);
        builder.Services.AddSingleton<StreamTracker>();
        builder.Services.AddSingleton<ApolloWatchdog>();
        builder.Services.AddSingleton<PcSupervisor>();
        builder.Services.AddSingleton(sp => new GameControl(
            sp.GetRequiredService<StreamTracker>(), platform.Time, sp.GetRequiredService<ILogger<GameControl>>(),
            platform.ApolloControl, platform.GameProcesses));
        // Tests drive the checks by hand through PcSupervisor.TickAsync and GameControl.Tick instead of the timers.
        if (runChecks)
        {
            builder.Services.AddHostedService(sp => sp.GetRequiredService<PcSupervisor>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<GameControl>());
        }

        var app = builder.Build();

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
                PairOutcome.NotOpen => Error(StatusCodes.Status409Conflict, "pairing_closed", "Open Pair handheld in the PocketHub tray menu first."),
                _ => Error(StatusCodes.Status401Unauthorized, "wrong_code", "That code is not right."),
            };
        });

        app.MapGet("/v1/status", (HttpContext context, Pairing pairing, PcSupervisor supervisor, IUserActivity activity, SettingsStore settings, TimeProvider time, GameControl games) =>
            Authorized(context, pairing) ?? Results.Json(StatusResponse.Build(supervisor, activity, settings.Current, time.GetUtcNow(), games)));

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
                KillOutcome.Killed or KillOutcome.ClosedByApollo => Results.Json(new { killed = result.Outcome == KillOutcome.Killed, apolloClosed = result.ApolloClosed, process }),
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
            var secret = context.Request.Headers[HookHeader].ToString();
            if (secret.Length == 0 || !Secrets.FixedTimeEquals(secret, settings.Current.HookSecret))
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            if (body is null || !StreamTracker.TryParseEvent(body.Event, out var ev))
                return Error(StatusCodes.Status400BadRequest, "bad_event", "Unknown event.");

            var game = string.IsNullOrWhiteSpace(body.AppName) && string.IsNullOrWhiteSpace(body.AppUuid)
                ? null
                : new StreamGame(Blank(body.AppUuid), Blank(body.AppName) ?? "");
            supervisor.Stream.Apply(ev, game, Blank(body.Client));
            return Results.NoContent();
        });
    }

    private static IResult? Authorized(HttpContext context, Pairing pairing)
    {
        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        var token = header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : null;
        return pairing.Authenticate(token) is null
            ? Error(StatusCodes.Status401Unauthorized, "unauthorized", "Pair this handheld with the PC first.")
            : null;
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

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = code, message }, statusCode: status);

    private static string? Blank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }
}

public sealed record LaunchRequest(string? Uuid, int? Width, int? Height, int? Fps, bool? Hdr, bool? Replace);
public sealed record PairRequest(string? Code, string? DeviceName);
public sealed record PairResponse(string Token, string DeviceId, string PcName);
public sealed record ApolloHookEvent(string? Event, string? AppUuid, string? AppName, string? Client);
