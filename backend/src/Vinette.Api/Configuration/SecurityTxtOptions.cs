using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "SecurityTxt" section: the organization's own <c>/.well-known/security.txt</c> (RFC 9116) in place of the file of the project (VIN-320). Without
/// <see cref="Contact"/> the file that ships with Vinette is served; with it, only what is written here is served, so a white-label installation names nobody else.
/// </summary>
public sealed partial class SecurityTxtOptions : IValidatableObject
{
    public const string SectionName = "SecurityTxt";

    /// <summary>Where to report a vulnerability: an <c>https:</c> or <c>mailto:</c> address.</summary>
    [StringLength(500)]
    public string? Contact { get; set; }

    /// <summary>The <c>https:</c> address of the organization's disclosure policy; optional.</summary>
    [StringLength(500)]
    public string? Policy { get; set; }

    /// <summary>The languages reports may be written in (<c>ru, en</c>); optional.</summary>
    [StringLength(100)]
    public string? PreferredLanguages { get; set; }

    /// <summary>Until when the file may be relied on; empty: the date of the file that ships with the release, which every release puts forward.</summary>
    public DateTimeOffset? Expires { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrEmpty(Contact))
        {
            if (!string.IsNullOrEmpty(Policy) || !string.IsNullOrEmpty(PreferredLanguages) || Expires is not null)
            {
                yield return new ValidationResult("SecurityTxt:Contact is required when another key of SecurityTxt is set.", [nameof(Contact)]);
            }

            yield break;
        }

        if (!IsAddress(Contact, Uri.UriSchemeHttps, Uri.UriSchemeMailto))
        {
            yield return new ValidationResult("SecurityTxt:Contact must be an https: or mailto: address.", [nameof(Contact)]);
        }

        if (!string.IsNullOrEmpty(Policy) && !IsAddress(Policy, Uri.UriSchemeHttps))
        {
            yield return new ValidationResult("SecurityTxt:Policy must be an https: address.", [nameof(Policy)]);
        }

        if (!string.IsNullOrEmpty(PreferredLanguages) && !Languages().IsMatch(PreferredLanguages))
        {
            yield return new ValidationResult("SecurityTxt:PreferredLanguages must be language tags separated by commas (ru, en).", [nameof(PreferredLanguages)]);
        }
    }

    // One line without spaces: what is set here cannot add a field of its own to the file.
    private static bool IsAddress(string value, params string[] schemes) =>
        !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) && Uri.TryCreate(value, UriKind.Absolute, out var uri) && schemes.Contains(uri.Scheme);

    [GeneratedRegex(@"\A[A-Za-z0-9-]+(, ?[A-Za-z0-9-]+)*\z")]
    private static partial Regex Languages();
}
