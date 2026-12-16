using System.Globalization;
using Microsoft.AspNetCore.DataProtection;

namespace Vinette.Api.Auth;

/// <summary>
/// The "known device" cookie (HAI-1154 S3). Wrong passwords from many addresses lock a mailbox as a whole, which anybody can use to keep its owner out. A
/// browser that has signed in to the mailbox before carries this cookie, and the owner there is let past the lock of the mailbox as a whole (the lock of the
/// mailbox and that address together, and the lock of the address, still apply, so a stolen cookie guesses no faster than anyone else). The cookie is the
/// mailbox and an end date, protected by the application's keys: nobody can make one, and it says nothing to whoever reads it. It is not a session: it
/// signs nobody in.
/// </summary>
public static class KnownDevice
{
    public const string Name = "__Host-vinette_device";

    /// <summary>How long a browser stays known after its last sign-in.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(180);

    private const string Purpose = "Vinette.KnownDevice.v1";

    /// <summary>Whether this browser has signed in to <paramref name="address"/> before, and not too long ago.</summary>
    public static bool Is(HttpContext http, string address, TimeProvider time)
    {
        if (!http.Request.Cookies.TryGetValue(Name, out var value) || string.IsNullOrEmpty(value))
        {
            return false;
        }

        try
        {
            var payload = Protector(http).Unprotect(value);
            var bar = payload.LastIndexOf('|');
            return bar > 0
                && string.Equals(payload[..bar], Normalize(address), StringComparison.Ordinal)
                && long.TryParse(payload[(bar + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var until)
                && until > time.GetUtcNow().ToUnixTimeSeconds();
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false; // not ours, or made with keys that are gone
        }
    }

    /// <summary>Marks this browser as known to <paramref name="address"/> (after a correct password), starting the period afresh.</summary>
    public static void Remember(HttpContext http, string address, TimeProvider time)
    {
        var until = time.GetUtcNow() + Lifetime;
        var value = Protector(http).Protect(Normalize(address) + "|" + until.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        http.Response.Cookies.Append(Name, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            IsEssential = true,
            Expires = until,
        });
    }

    private static string Normalize(string address) => Vinette.Core.Mail.MailboxKey.Of(address);

    private static IDataProtector Protector(HttpContext http) => http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose);
}
