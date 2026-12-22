using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Vinette.Api.Configuration;

/// <summary>How users sign in (<c>Auth:Mode</c>). One mode per instance; they are not mixed.</summary>
public enum AuthMode
{
    /// <summary>The mailbox address and password, as the mail server knows them.</summary>
    Password,

    /// <summary>The organization's identity provider (OpenID Connect); the mail server takes its access token (ADR-0012).</summary>
    Oidc,
}

/// <summary>Sign-in mode and, for <see cref="AuthMode.Oidc"/>, the identity provider (<c>Auth</c> section).</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public AuthMode Mode { get; set; } = AuthMode.Password;

    public OidcOptions Oidc { get; set; } = new();
}

/// <summary>The identity provider (<c>Auth:Oidc</c>), read only when <c>Auth:Mode</c> is <see cref="AuthMode.Oidc"/>.</summary>
public sealed class OidcOptions
{
    /// <summary>The provider's issuer address, e.g. <c>https://sso.example.org/realms/mail</c>; <c>/.well-known/openid-configuration</c> is read from it.</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>The secret of the confidential client. Never logged; give it by environment variable or a secret, not in a file that is committed.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>The claim of the identity token that holds the mailbox address (also the user's name in Vinette).</summary>
    [Required(AllowEmptyStrings = false)]
    [StringLength(64)]
    public string MailboxClaim { get; set; } = "email";

    /// <summary>
    /// With <see cref="MailboxClaim"/> = <c>email</c>, sign-in needs the identity token to say <c>email_verified: true</c> (VIN-178). The address names the mailbox
    /// and the mail server trusts it too: a provider that lets people write their own address without proving it would let anybody into any mailbox. Turn it off
    /// only where the address cannot be edited by the user and the provider does not send the claim (use a claim that the user cannot change).
    /// </summary>
    public bool RequireVerifiedEmail { get; set; } = true;

    /// <summary>Domains whose addresses may sign in, separated by spaces or commas (<c>example.org mail.example.org</c>); empty: any domain.</summary>
    [StringLength(1000)]
    public string? AllowedDomains { get; set; }

    /// <summary>The domains of <see cref="AllowedDomains"/>, lower case, one by one.</summary>
    public string[] AllowedDomainList() =>
        (AllowedDomains ?? string.Empty)
            .Split([' ', ',', ';', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.TrimStart('@').ToLowerInvariant())
            .ToArray();

    /// <summary>
    /// What is asked of the provider, separated by spaces. <c>offline_access</c> is what gives the refresh token; without it the session ends with the
    /// access token. A string, not a list: a list from the environment would be added to the default one instead of replacing it.
    /// </summary>
    public string Scope { get; set; } = "openid email offline_access";

    /// <summary>The scopes of <see cref="Scope"/>, one by one.</summary>
    public string[] ScopeList() => Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The text of the sign-in button ("Sign in with {DisplayName}"); empty says "your organization".</summary>
    [StringLength(60)]
    public string? DisplayName { get; set; }

    /// <summary>How long a refresh token is taken to live when the provider does not say (<c>refresh_expires_in</c>). It bounds a scheduled message.</summary>
    [Range(typeof(TimeSpan), "00:05:00", "30.00:00:00")]
    public TimeSpan RefreshTokenLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>
    /// Signing out of Vinette also ends the person's session at the provider (its <c>end_session_endpoint</c>): the browser is sent there with the identity token
    /// as a hint and comes back to the sign-in screen. Off by default, because the provider must have the return address (<c>https://&lt;host&gt;/login</c>)
    /// registered, or it shows its own error page.
    /// </summary>
    public bool EndProviderSession { get; set; }

    /// <summary>
    /// The levels of authentication (<c>acr</c> claim of the identity token) that may sign in, separated by spaces or commas; one of them is enough. Empty (default): not checked.
    /// A sign-in whose token has none of them is refused (VIN-308, ADR-0036). The values are the provider's own (for example <c>urn:example:mfa</c>).
    /// </summary>
    [StringLength(500)]
    public string? RequiredAcr { get; set; }

    /// <summary>The values of <see cref="RequiredAcr"/>, one by one.</summary>
    public string[] RequiredAcrList() => SplitList(RequiredAcr);

    /// <summary>
    /// The methods of authentication (<c>amr</c> claim, RFC 8176; for example <c>mfa</c>, <c>hwk</c>, <c>otp</c>) of which the identity token must name at least one, separated by spaces or commas.
    /// Empty (default): not checked. A sign-in without one of them is refused (VIN-308, ADR-0036).
    /// </summary>
    [StringLength(500)]
    public string? RequiredAmr { get; set; }

    /// <summary>The values of <see cref="RequiredAmr"/>, one by one.</summary>
    public string[] RequiredAmrList() => SplitList(RequiredAmr);

    /// <summary>
    /// Where Vinette remembers which person (<c>iss</c> and <c>sub</c> of the identity token) each mailbox belongs to: <c>File</c> (default; one instance) or <c>Redis</c> (several instances, ADR-0032;
    /// needs <c>Redis:ConnectionString</c>). See ADR-0036.
    /// </summary>
    public DocumentStoreKind Store { get; set; } = DocumentStoreKind.File;

    /// <summary>With <c>Store=Redis</c>: move the <c>*.json</c> files of the <c>oidc-subjects</c> directory into Redis at start (default on; they are renamed to <c>*.json.migrated</c>).</summary>
    public bool ImportFromFiles { get; set; } = true;

    /// <summary>With <c>Store=Redis</c>: the way back. Writes every record from Redis into files and empties it in Redis at start (instead of the import); then set <c>Store=File</c>.</summary>
    public bool ExportToFiles { get; set; }

    private static string[] SplitList(string? value) =>
        (value ?? string.Empty).Split([' ', ',', ';', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Takes the provider's back-channel logout calls (<c>POST /api/v1/auth/oidc/backchannel-logout</c>, ADR-0038): a sign-out there ends the sessions here at once.
    /// Off by default: the address takes no session, so it exists only when asked for.
    /// </summary>
    public bool BackChannelLogout { get; set; }

    /// <summary>Plain HTTP for the provider's metadata. Off: only for a test provider on a developer's machine.</summary>
    public bool AllowInsecureMetadata { get; set; }
}

/// <summary>For <c>Auth:Mode</c> = <c>Oidc</c> the provider must be named; the data annotations already hold for the rest.</summary>
public sealed class AuthOptionsValidator : IValidateOptions<AuthOptions>
{
    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Mode != AuthMode.Oidc)
        {
            return ValidateOptionsResult.Success;
        }

        var oidc = options.Oidc;
        var failures = new List<string>();
        if (!Uri.TryCreate(oidc.Authority, UriKind.Absolute, out var authority)
            || (authority.Scheme != Uri.UriSchemeHttps && !(oidc.AllowInsecureMetadata && authority.Scheme == Uri.UriSchemeHttp)))
        {
            failures.Add("Auth:Oidc:Authority must be the https address of the identity provider.");
        }

        if (string.IsNullOrWhiteSpace(oidc.ClientId))
        {
            failures.Add("Auth:Oidc:ClientId is required when Auth:Mode is Oidc.");
        }

        if (string.IsNullOrWhiteSpace(oidc.ClientSecret))
        {
            failures.Add("Auth:Oidc:ClientSecret is required when Auth:Mode is Oidc.");
        }

        if (!oidc.ScopeList().Contains("openid", StringComparer.Ordinal))
        {
            failures.Add("Auth:Oidc:Scope must include \"openid\".");
        }

        if (oidc.RefreshTokenLifetime < TimeSpan.FromMinutes(5) || oidc.RefreshTokenLifetime > TimeSpan.FromDays(30))
        {
            failures.Add("Auth:Oidc:RefreshTokenLifetime must be between 5 minutes and 30 days.");
        }

        foreach (var domain in oidc.AllowedDomainList())
        {
            if (domain.Length == 0 || domain.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')))
            {
                failures.Add("Auth:Oidc:AllowedDomains must list domain names (example.org), separated by spaces or commas.");
                break;
            }
        }

        foreach (var value in oidc.RequiredAcrList().Concat(oidc.RequiredAmrList()))
        {
            if (value.Length > 200 || value.Any(char.IsControl))
            {
                failures.Add("Auth:Oidc:RequiredAcr and RequiredAmr must be lists of values (one or more, separated by spaces or commas) of at most 200 characters.");
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(oidc.MailboxClaim))
        {
            failures.Add("Auth:Oidc:MailboxClaim must not be empty.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
