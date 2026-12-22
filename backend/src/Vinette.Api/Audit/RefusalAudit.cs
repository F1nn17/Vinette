using System.Security.Claims;
using Vinette.Api.Auth;

namespace Vinette.Api.Audit;

/// <summary>Why a request was refused by a security control: set where the answer alone does not say it.</summary>
public enum RefusalReason
{
    /// <summary>The CSRF token is missing or not valid.</summary>
    Csrf,

    /// <summary>The request comes from another site (Origin or Referer).</summary>
    Origin,

    /// <summary>A query parameter is given more than once.</summary>
    RepeatedParameter,
}

/// <summary>
/// A limit on how many refusals are written to the audit log, so that a flood of bad requests does not fill the disk: at most
/// <see cref="PerSource"/> of one kind from one address and <see cref="Total"/> in all, per minute. What was left out is counted and the
/// number is given with the next event that is written. In the memory of one instance.
/// </summary>
public sealed class RefusalThrottle(TimeProvider time)
{
    public const int PerSource = 10;
    public const int Total = 120;

    private readonly object gate = new();
    private readonly Dictionary<(string Source, string Kind), int> counts = [];
    private DateTimeOffset windowStart = DateTimeOffset.MinValue;
    private int written;
    private long suppressed;

    /// <summary>Whether an event may be written now; <paramref name="leftOut"/> is how many were not written since the last one that was.</summary>
    public bool TryTake(string source, string kind, out long leftOut)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (now - windowStart >= TimeSpan.FromMinutes(1))
            {
                windowStart = now;
                written = 0;
                counts.Clear(); // at most Total entries ever: one is added only when an event is written
            }

            var key = (source, kind);
            var count = counts.GetValueOrDefault(key);
            if (written >= Total || count >= PerSource)
            {
                suppressed++;
                leftOut = 0;
                return false;
            }

            counts[key] = count + 1;
            written++;
            leftOut = suppressed;
            suppressed = 0;
            return true;
        }
    }
}

/// <summary>
/// Writes to the audit log every refusal of a security control (VIN-330, ASVS 5.0 16.3.2, 16.3.3): 401 and 403 (<c>access.denied</c>), and a
/// missing CSRF token, a foreign origin, a repeated query parameter and a rate limit (<c>request.rejected</c>). One place for all of them: it looks
/// at the answer, so a new endpoint is covered without doing anything. Only the method, the route pattern (never the path or the query: they
/// hold folder names and search words) and the status go to the log; no header, cookie, token or body.
/// </summary>
public sealed class RefusalAuditMiddleware(RequestDelegate next, IAuditLog audit, RefusalThrottle throttle)
{
    private static readonly object ReasonKey = new();

    public static void Mark(HttpContext context, RefusalReason reason) => context.Items[ReasonKey] = reason;

    public async Task InvokeAsync(HttpContext context)
    {
        // Read now: an exception handler further down clears the endpoint.
        var endpoint = context.GetEndpoint();
        await next(context);
        Record(context, endpoint ?? context.GetEndpoint());
    }

    private void Record(HttpContext context, Endpoint? endpoint)
    {
        var status = context.Response.StatusCode;
        var reason = context.Items.TryGetValue(ReasonKey, out var marked) ? (RefusalReason?)marked : null;
        var (type, outcome) = (reason, status) switch
        {
            (RefusalReason.Csrf, _) => ("request.rejected", "csrf"),
            (RefusalReason.Origin, _) => ("request.rejected", "origin"),
            (RefusalReason.RepeatedParameter, _) => ("request.rejected", "repeated_parameter"),
            (_, StatusCodes.Status401Unauthorized) => ("access.denied", "unauthenticated"),
            (_, StatusCodes.Status403Forbidden) => ("access.denied", "forbidden"),
            (_, StatusCodes.Status429TooManyRequests) => ("request.rejected", "rate_limited"),
            _ => (null, null),
        };
        if (type is null || IsSignedOutProbe(context) || IsWrongPassword(context))
        {
            return;
        }

        var ip = context.Connection.RemoteIpAddress?.ToString();
        if (!throttle.TryTake(ip ?? string.Empty, outcome!, out var leftOut))
        {
            return;
        }

        var details = new Dictionary<string, string>
        {
            ["method"] = context.Request.Method,
            ["route"] = (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "(none)",
            ["status"] = status.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (leftOut > 0)
        {
            details["suppressed"] = leftOut.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        audit.Record(new AuditEvent(type, outcome!, context.User.FindFirstValue(ClaimTypes.Name), ip, details));
    }

    /// <summary>A sign-in with a wrong password is already in the log, as <c>auth.login failed</c> with the address.</summary>
    private static bool IsWrongPassword(HttpContext context) =>
        context.Response.StatusCode == StatusCodes.Status401Unauthorized
        && context.Request.Path.Equals("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase);

    /// <summary>A page that nobody is signed in to asks who is there, once per load: not an attempt at anything.</summary>
    private static bool IsSignedOutProbe(HttpContext context) =>
        context.Response.StatusCode == StatusCodes.Status401Unauthorized
        && HttpMethods.IsGet(context.Request.Method)
        && context.Request.Path.Equals("/api/v1/me", StringComparison.OrdinalIgnoreCase)
        && SessionCookie.Read(context.Request) is null
        && context.Request.Headers.Authorization.Count == 0;
}
