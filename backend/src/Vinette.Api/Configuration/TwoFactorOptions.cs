using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "TwoFactor" section: a second step of signing in with a password (VIN-213, ADR-0025). A user turns it on in the settings with an authenticator
/// app (TOTP) or a passkey; Vinette then asks for it after the password. Not offered where people sign in through the organization (the identity provider
/// does that). The documents are kept in the <c>two-factor</c> directory inside <c>Settings:Path</c>, and need the same persistent storage and backup.
/// </summary>
public sealed class TwoFactorOptions : IValidatableObject
{
    public const string SectionName = "TwoFactor";

    /// <summary>Whether users may turn on a second factor. On by default; turning it off here also lifts the second step for those who had it (they sign in with the password alone).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The name an authenticator app shows for the account; empty uses the product name of the branding.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Passkeys (WebAuthn). On by default; they need an address with HTTPS (a browser refuses them on plain HTTP, except on localhost).</summary>
    public bool PasskeysEnabled { get; set; } = true;

    /// <summary>The domain the passkeys belong to; empty uses the host name of the address the page was opened at. Set it when the same installation is reached under several names.</summary>
    public string RelyingPartyId { get; set; } = string.Empty;

    /// <summary>The addresses (<c>https://mail.example.com</c>) the page may be opened at when it asks for a passkey; empty accepts the address the request came to.</summary>
    public List<string> Origins { get; set; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Issuer.Length > 64 || Issuer.Contains(':', StringComparison.Ordinal))
        {
            yield return new ValidationResult("Issuer must be at most 64 characters and have no colon.", [nameof(Issuer)]);
        }

        foreach (var origin in Origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) || uri.PathAndQuery != "/")
            {
                yield return new ValidationResult($"Origin '{origin}' must be an address such as https://mail.example.com (HTTPS, no path).", [nameof(Origins)]);
            }
        }
    }
}
