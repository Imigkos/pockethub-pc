using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace PocketHub.Pc;

/// <summary>How a handheld's traffic reaches this PC.</summary>
public enum ConnectionPath
{
    /// <summary>A home network address (or this PC itself): no Tailscale on the PC's side.</summary>
    Lan,
    /// <summary>Tailscale, straight between the two devices.</summary>
    TailscaleDirect,
    /// <summary>Tailscale, through another device of the tailnet set up as a peer relay.</summary>
    TailscalePeerRelay,
    /// <summary>Tailscale, through one of Tailscale's own relay servers (DERP). Usually the slowest.</summary>
    TailscaleRelay,
    /// <summary>A Tailscale address, but Tailscale on this PC couldn't say how it is connected.</summary>
    TailscaleUnknown,
}

/// <summary>The answer to GET /v1/connection. Schema 1; add fields, never rename them.</summary>
/// <param name="Client">The address this PC sees the caller at.</param>
/// <param name="RelayRegion">The Tailscale relay in use, such as "fra"; only set for <see cref="ConnectionPath.TailscaleRelay"/>.</param>
public sealed record ConnectionResponse(int Schema, ConnectionPath Path, string Client, string? RelayRegion);

public interface ITailscale
{
    /// <summary>The output of <c>tailscale status --json</c>, or null when Tailscale isn't installed or doesn't answer.</summary>
    Task<string?> StatusJsonAsync(CancellationToken cancellationToken);
}

/// <summary>Reads Tailscale's status through its command line program.</summary>
public sealed class TailscaleCli(string programPath, TimeSpan? timeout = null) : ITailscale
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(3);

    public async Task<string?> StatusJsonAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(programPath)) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(programPath, ["status", "--json"])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            },
        };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return null;
        }
        try
        {
            var output = await process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return process.ExitCode == 0 ? output : null;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
                // Exited in between.
            }
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }
}

/// <summary>Speed test download and connection path, so the handheld can check its real link to this PC.</summary>
public static class ConnectionCheck
{
    private const int MaxMegabytes = 64;
    private static readonly byte[] Filler = CreateFiller();

    internal static void Map(WebApplication app)
    {
        // Same contract as the home server's speed test: N MiB of filler that the handheld times.
        app.MapGet("/v1/speedtest", async (HttpContext context, Pairing pairing) =>
        {
            if (PcApi.Authorized(context, pairing) is { } denied)
            {
                await denied.ExecuteAsync(context);
                return;
            }
            var asked = context.Request.Query["mb"].ToString();
            var megabytes = 16;
            if (asked.Length > 0 && (!int.TryParse(asked, out megabytes) || megabytes is < 1 or > MaxMegabytes))
            {
                await PcApi.Error(StatusCodes.Status400BadRequest, "bad_request", $"mb must be 1-{MaxMegabytes}.").ExecuteAsync(context);
                return;
            }
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = megabytes * 1048576L;
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                for (var left = megabytes * 1048576L; left > 0; left -= Filler.Length)
                    await context.Response.Body.WriteAsync(Filler, context.RequestAborted);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                // The handheld stops reading once its few seconds are up.
            }
        });

        app.MapGet("/v1/connection", async (HttpContext context, Pairing pairing, PcPlatform platform) =>
        {
            if (PcApi.Authorized(context, pairing) is { } denied) return denied;
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(await ReadAsync(context.Connection.RemoteIpAddress!, platform.Tailscale, context.RequestAborted));
        });
    }

    public static async Task<ConnectionResponse> ReadAsync(IPAddress client, ITailscale? tailscale, CancellationToken cancellationToken)
    {
        if (client.IsIPv4MappedToIPv6) client = client.MapToIPv4();
        if (!NetworkPolicy.IsTailscale(client)) return new ConnectionResponse(1, ConnectionPath.Lan, client.ToString(), null);
        var status = tailscale is null ? null : await tailscale.StatusJsonAsync(cancellationToken);
        var (path, region) = status is null ? (ConnectionPath.TailscaleUnknown, null) : PathTo(client, status);
        return new ConnectionResponse(1, path, client.ToString(), region);
    }

    /// <summary>
    /// Finds the peer with address <paramref name="client"/> in Tailscale's status. <c>CurAddr</c> is set only while the
    /// peers talk directly and <c>PeerRelay</c> only through a peer relay. <c>Relay</c> names the peer's relay server even
    /// when it isn't used, so it counts only when both are empty and the peer is active.
    /// </summary>
    public static (ConnectionPath Path, string? RelayRegion) PathTo(IPAddress client, string statusJson)
    {
        try
        {
            using var json = JsonDocument.Parse(statusJson);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object)
                return (ConnectionPath.TailscaleUnknown, null);
            foreach (var entry in peers.EnumerateObject())
            {
                var peer = entry.Value;
                if (peer.ValueKind != JsonValueKind.Object || !HasAddress(peer, client)) continue;
                if (Text(peer, "PeerRelay") is not null) return (ConnectionPath.TailscalePeerRelay, null);
                if (Text(peer, "CurAddr") is not null) return (ConnectionPath.TailscaleDirect, null);
                var active = peer.TryGetProperty("Active", out var a) && a.ValueKind == JsonValueKind.True;
                return active && Text(peer, "Relay") is { } region
                    ? (ConnectionPath.TailscaleRelay, region)
                    : (ConnectionPath.TailscaleUnknown, null);
            }
        }
        catch (JsonException)
        {
            // Not the JSON we know: say so rather than guess.
        }
        return (ConnectionPath.TailscaleUnknown, null);
    }

    private static bool HasAddress(JsonElement peer, IPAddress client) =>
        peer.TryGetProperty("TailscaleIPs", out var ips) && ips.ValueKind == JsonValueKind.Array
        && ips.EnumerateArray().Any(ip => ip.ValueKind == JsonValueKind.String && IPAddress.TryParse(ip.GetString(), out var parsed) && parsed.Equals(client));

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static byte[] CreateFiller()
    {
        // Random, so nothing on the way can compress it and flatter the result.
        var bytes = new byte[65536];
        new Random(1).NextBytes(bytes);
        return bytes;
    }
}
