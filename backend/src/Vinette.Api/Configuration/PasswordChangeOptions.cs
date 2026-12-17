using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "PasswordChange" section: letting a user change the password of the mailbox (VIN-208, ADR-0022). Dovecot has no command for it (where the
/// passwords live is the administrator's choice: a file, SQL, LDAP), so Vinette hands the change to a small service of the administrator over HTTP.
/// </summary>
public sealed class PasswordChangeOptions : IValidatableObject
{
    public const string SectionName = "PasswordChange";

    /// <summary>Whether users may change their password in Vinette. Off by default: it needs the service below. Not offered in the SSO mode.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The address that is asked to change the password: <c>POST</c> with a JSON body <c>{"user","oldPassword","newPassword"}</c> and
    /// <c>Authorization: Bearer {Secret}</c>. 2xx is done; 4xx is a refusal (the body may say <c>{"code":"weak"|"wrong_password"}</c>); anything else, or no
    /// answer, is "unavailable". Must be https, except to this machine (a script next to the application). Redirects are not followed.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>The secret that proves to the service that the call is from Vinette. Keep it in a Secret (<c>VINETTE_PasswordChange__Secret</c>), not in a file.</summary>
    public string? Secret { get; set; }

    /// <summary>How long the service may take (default 15 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The shortest new password Vinette accepts before asking the service (default 10). The service may demand more.</summary>
    [Range(1, 128)]
    public int MinLength { get; set; } = 10;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            yield return new ValidationResult("Url must be an https address (http only to this machine).", [nameof(Url)]);
        }

        if (string.IsNullOrWhiteSpace(Secret) || Secret.Length < 16)
        {
            yield return new ValidationResult("Secret must be set, at least 16 characters.", [nameof(Secret)]);
        }

        if (Timeout < TimeSpan.FromSeconds(1) || Timeout > TimeSpan.FromMinutes(2))
        {
            yield return new ValidationResult("Timeout must be between 1 second and 2 minutes.", [nameof(Timeout)]);
        }
    }
}
