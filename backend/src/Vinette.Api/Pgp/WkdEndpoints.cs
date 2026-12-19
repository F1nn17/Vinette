using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;

namespace Vinette.Api.Pgp;

/// <summary>A key found for an address.</summary>
/// <param name="Key">The OpenPGP public key as the recipient's domain published it (binary, base64). The browser reads it, shows the fingerprint and asks before it is kept.</param>
/// <param name="Method"><c>advanced</c> or <c>direct</c>: which of the two places of the Web Key Directory held it.</param>
public sealed record WkdKeyDto(string Key, string Method);

/// <summary>Allows each mailbox a number of lookups a minute; the counters live in memory only and hold no address of a recipient.</summary>
public sealed class WkdLimiter(IOptions<WkdOptions> options, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> windows = new(StringComparer.Ordinal);

    /// <summary>Takes one lookup for <paramref name="mailbox"/>; returns how long to wait when the minute is used up, else <c>null</c>.</summary>
    public TimeSpan? TryAcquire(string mailbox)
    {
        var now = time.GetUtcNow();
        var window = windows.GetOrAdd(mailbox, _ => new Queue<DateTimeOffset>());
        lock (window)
        {
            while (window.Count > 0 && now - window.Peek() >= TimeSpan.FromMinutes(1))
            {
                _ = window.Dequeue();
            }

            if (window.Count >= options.Value.MaxLookupsPerMinute)
            {
                return TimeSpan.FromMinutes(1) - (now - window.Peek());
            }

            window.Enqueue(now);
        }

        if (windows.Count > 10_000)
        {
            foreach (var key in windows.Where(p => { lock (p.Value) { return p.Value.Count == 0 || now - p.Value.Peek() >= TimeSpan.FromMinutes(1); } }).Select(p => p.Key).ToList())
            {
                _ = windows.TryRemove(key, out _);
            }
        }

        return null;
    }
}

/// <summary>
/// <c>GET /pgp/wkd?address=…</c> (VIN-269, ADR-0027): the public OpenPGP key of a recipient, found on the recipient's own domain. It only finds: the browser shows the
/// fingerprint and the user decides. Nothing about the lookup (the address, the domain, the key) is logged or audited.
/// </summary>
public static class WkdEndpoints
{
    public static IEndpointRouteBuilder MapWkd(this IEndpointRouteBuilder api)
    {
        api.MapGet("/pgp/wkd", FindAsync)
            .WithName("FindPgpKey")
            .WithTags("Mail")
            .Produces<WkdKeyDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        return api;
    }

    private static async Task<IResult> FindAsync(string? address, HttpContext http, IWkdKeyFinder finder, WkdLimiter limiter, CancellationToken cancellationToken)
    {
        if (!finder.Enabled)
        {
            return Problem(StatusCodes.Status404NotFound, "Looking up keys of recipients is not available here.", ErrorCodes.WkdDisabled);
        }

        var session = http.GetSession() ?? throw new InvalidOperationException("The request has no session; the endpoint must require authentication.");
        if (limiter.TryAcquire(session.Address) is { } wait)
        {
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Problem(StatusCodes.Status429TooManyRequests, "Too many keys were looked up in a short time. Try again in a minute.", ErrorCodes.WkdRateLimited);
        }

        var result = await finder.FindAsync(address ?? string.Empty, cancellationToken);
        http.Response.Headers.CacheControl = "private, no-store";
        return result.Status switch
        {
            WkdStatus.Found => Results.Ok(new WkdKeyDto(Convert.ToBase64String(result.Key!), result.Method!)),
            WkdStatus.BadAddress => Problem(StatusCodes.Status400BadRequest, "This is not an address a key can be looked up for.", ErrorCodes.BadRequest),
            WkdStatus.Disabled => Problem(StatusCodes.Status404NotFound, "Looking up keys of recipients is not available here.", ErrorCodes.WkdDisabled),
            _ => Problem(StatusCodes.Status404NotFound, "No key was found for this address.", ErrorCodes.WkdNotFound),
        };
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
