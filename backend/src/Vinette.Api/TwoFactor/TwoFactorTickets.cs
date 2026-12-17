using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Vinette.Api.TwoFactor;

/// <summary>
/// Short-lived tokens that carry a step of setting up or signing in from one request to the next without the server keeping anything: encrypted and signed by
/// Data Protection, tied to one mailbox and one purpose, and good for a few minutes. What one holds is only what the browser is shown anyway (the secret of
/// the authenticator app it is setting up, the challenge a passkey must sign), never a password.
/// </summary>
public sealed class TwoFactorTickets(IDataProtectionProvider provider, TimeProvider time)
{
    private readonly ITimeLimitedDataProtector protector = provider.CreateProtector("Vinette.TwoFactor.Ticket.v1").ToTimeLimitedDataProtector();

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public string Issue(string purpose, string mailbox, string payload)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Body(purpose, mailbox, payload));
        return protector.Protect(System.Text.Encoding.UTF8.GetString(body), time.GetUtcNow() + Lifetime);
    }

    /// <summary>The payload, or null when the ticket is forged, expired, or for another mailbox or purpose.</summary>
    public string? Read(string? ticket, string purpose, string mailbox)
    {
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 8192)
        {
            return null;
        }

        try
        {
            var json = protector.Unprotect(ticket, out var expiration);
            if (expiration < time.GetUtcNow())
            {
                return null;
            }

            var body = JsonSerializer.Deserialize<Body>(json);
            return body is not null
                && string.Equals(body.Purpose, purpose, StringComparison.Ordinal)
                && string.Equals(body.Mailbox, mailbox, StringComparison.Ordinal)
                ? body.Payload
                : null;
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
        {
            return null;
        }
    }

    private sealed record Body(string Purpose, string Mailbox, string Payload);
}
