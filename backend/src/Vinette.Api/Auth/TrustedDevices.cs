using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;

namespace Vinette.Api.Auth;

/// <summary>
/// The trusted browsers of a mailbox (VIN-338, ADR-0039). Wrong passwords from many addresses lock a mailbox as a whole, which anybody can use to keep its owner out; a browser that
/// has signed in before is let past that one lock. It is not a session and it signs nobody in: the password and the second step are asked for as always, and the locks of the client
/// address and of the pair of mailbox and address apply to it like to anybody. The cookie is a random token; the server keeps only its hash, an end date and the number of wrong
/// passwords and codes given with it since the last sign-in. At <see cref="LoginRateLimitOptions.MaxFailuresPerTrustedDevice"/> of them the trust is withdrawn, so that a stolen cookie
/// buys that many guesses past the lock and no more. A password change and "sign out everywhere" withdraw all of them.
/// </summary>
public sealed partial class TrustedDevices(ITrustedDeviceStore store, IOptions<LoginRateLimitOptions> options, TimeProvider time, IAuditLog audit, ILogger<TrustedDevices> logger)
{
    public const string CookieName = "__Host-vinette_device";

    /// <summary>The most browsers of one mailbox; a new one takes the place of the one that signed in longest ago.</summary>
    public const int MaxPerMailbox = 10;

    private const int TokenBytes = 32;

    private bool Enabled => options.Value.TrustedDeviceLifetime > TimeSpan.Zero;

    /// <summary>The hash of this browser's token if it is trusted for <paramref name="address"/> now, else null.</summary>
    public async Task<string?> RecogniseAsync(HttpContext http, string address, CancellationToken cancellationToken)
    {
        if (!Enabled || HashOfCookie(http) is not { } hash)
        {
            return null;
        }

        var now = time.GetUtcNow();
        IReadOnlyList<TrustedDevice> devices;
        try
        {
            devices = await store.GetAsync(address, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotAvailable(logger, exception.GetType().Name);
            return null; // nobody is trusted: the ordinary locks apply
        }

        return devices.Any(d => d.Hash == hash && d.ExpiresAt > now && d.Failures < options.Value.MaxFailuresPerTrustedDevice) ? hash : null;
    }

    /// <summary>Counts a wrong password or code given by the trusted browser; at the limit it stops being trusted.</summary>
    public async Task RegisterFailureAsync(string address, string? device, string? clientIp, CancellationToken cancellationToken)
    {
        if (device is null)
        {
            return;
        }

        var limit = options.Value.MaxFailuresPerTrustedDevice;
        var withdrawn = false;
        await store.UpdateAsync(
            address,
            current =>
            {
                withdrawn = current.Any(d => d.Hash == device && d.Failures + 1 >= limit);
                return [.. current.Select(d => d.Hash == device ? d with { Failures = d.Failures + 1 } : d).Where(d => d.Failures < limit)];
            },
            cancellationToken).ConfigureAwait(false);
        if (withdrawn)
        {
            audit.Record(new AuditEvent("auth.trusted_device", "revoked", address, clientIp, new Dictionary<string, string> { ["reason"] = "failures" }));
        }
    }

    /// <summary>After a sign-in with everything it asks for: this browser gets a new token (its old one stops counting) and the period starts afresh.</summary>
    public async Task RememberAsync(HttpContext http, string address, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var previous = HashOfCookie(http);
        var now = time.GetUtcNow();
        var added = new TrustedDevice(Hash(token), now, now + options.Value.TrustedDeviceLifetime, 0);
        try
        {
            await store.UpdateAsync(
                address,
                current =>
                [
                    .. current
                        .Where(d => d.Hash != previous && d.ExpiresAt > now)
                        .OrderByDescending(d => d.CreatedAt)
                        .Take(MaxPerMailbox - 1),
                    added,
                ],
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotAvailable(logger, exception.GetType().Name);
            return; // the sign-in does not fail for this: the browser is just not trusted
        }

        http.Response.Cookies.Append(CookieName, token, Cookie(added.ExpiresAt));
    }

    /// <summary>No browser of the mailbox is trusted any more (password change, "sign out everywhere").</summary>
    public Task RevokeAllAsync(string address, CancellationToken cancellationToken) => store.UpdateAsync(address, _ => [], cancellationToken);

    /// <summary>Takes the cookie off this browser.</summary>
    public static void Forget(HttpResponse response) => response.Cookies.Delete(CookieName, Cookie(null));

    [LoggerMessage(Level = LogLevel.Warning, Message = "The trusted browsers cannot be read or written ({Reason}): no browser is let past the lock of a mailbox")]
    private static partial void LogNotAvailable(ILogger logger, string reason);

    private static CookieOptions Cookie(DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
        Expires = expires,
    };

    private static string? HashOfCookie(HttpContext http) =>
        http.Request.Cookies.TryGetValue(CookieName, out var token) && token is { Length: > 0 and <= 128 } ? Hash(token) : null;

    /// <summary>The token is 256 random bits, so a plain hash is enough: there is nothing to guess from it.</summary>
    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
