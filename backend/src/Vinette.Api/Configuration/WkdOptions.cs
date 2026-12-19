using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Pgp:Wkd" section: finding the OpenPGP public key of a recipient on the recipient's own domain (Web Key Directory, VIN-269, ADR-0027). The server makes the
/// request, never the browser; it follows the rules of the pictures proxy (https only, public addresses, no redirects) and keeps no address and no key in logs or metrics.
/// </summary>
public sealed class WkdOptions : IValidatableObject
{
    public const string SectionName = "Pgp:Wkd";

    /// <summary>Whether the server looks keys up. On by default; off, the user adds the keys of recipients by hand.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long one request to a recipient's domain may take (default 8 seconds).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>The largest key accepted, in bytes (default 128 KiB). A larger answer is not a key worth taking.</summary>
    [Range(1024, 4 * 1024 * 1024)]
    public int MaxKeyBytes { get; set; } = 128 * 1024;

    /// <summary>How long a found key is remembered, so that writing to the same person again asks nobody (default 1 hour).</summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long "no key" is remembered (default 10 minutes).</summary>
    public TimeSpan NegativeCacheTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The most lookups one mailbox may make in a minute (default 20).</summary>
    [Range(1, 10_000)]
    public int MaxLookupsPerMinute { get; set; } = 20;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (RequestTimeout <= TimeSpan.Zero || RequestTimeout > TimeSpan.FromMinutes(1))
        {
            yield return new ValidationResult("RequestTimeout must be longer than zero and not longer than a minute.", [nameof(RequestTimeout)]);
        }

        if (CacheTtl < TimeSpan.Zero || CacheTtl > TimeSpan.FromDays(1))
        {
            yield return new ValidationResult("CacheTtl must be between zero and a day.", [nameof(CacheTtl)]);
        }

        if (NegativeCacheTtl < TimeSpan.Zero || NegativeCacheTtl > TimeSpan.FromHours(6))
        {
            yield return new ValidationResult("NegativeCacheTtl must be between zero and six hours.", [nameof(NegativeCacheTtl)]);
        }
    }
}
