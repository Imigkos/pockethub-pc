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
    TimeProvider Time);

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
        // Tests drive the checks by hand through PcSupervisor.TickAsync instead of the timer.
        if (runChecks) builder.Services.AddHostedService(sp => sp.GetRequiredService<PcSupervisor>());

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

        app.MapGet("/v1/status", (HttpContext context, Pairing pairing, PcSupervisor supervisor, IUserActivity activity, SettingsStore settings, TimeProvider time) =>
            Authorized(context, pairing) ?? Results.Json(StatusResponse.Build(supervisor, activity, settings.Current, time.GetUtcNow())));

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

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = code, message }, statusCode: status);

    private static string? Blank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 200 ? cleaned[..200] : cleaned;
    }
}

public sealed record PairRequest(string? Code, string? DeviceName);
public sealed record PairResponse(string Token, string DeviceId, string PcName);
public sealed record ApolloHookEvent(string? Event, string? AppUuid, string? AppName, string? Client);
