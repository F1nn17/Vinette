using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>Bound to the "Security:LoginRateLimit" section: protection of the sign-in form against password guessing.</summary>
public sealed class LoginRateLimitOptions : IValidatableObject
{
    public const string SectionName = "Security:LoginRateLimit";

    /// <summary>
    /// Wrong passwords for one mailbox from one client before that client is locked out of that mailbox (the lock then grows 1, 2, 4 ... minutes).
    /// Counted per pair of mailbox and client, so that somebody who guesses at a mailbox cannot lock its owner out from another address. When the client
    /// address is not known the mailbox is counted as a whole, with this number.
    /// </summary>
    [Range(1, 1000)]
    public int MaxFailuresPerAccount { get; set; } = 5;

    /// <summary>
    /// Wrong passwords for one mailbox from all clients together before the mailbox is locked for everyone, the owner too. Much higher than
    /// <see cref="MaxFailuresPerAccount"/>: a guesser from one place is stopped long before (by the pair and by <see cref="MaxFailuresPerIp"/>), and only a
    /// guess from very many places gets here; it is the last wall against passwords tried from a botnet.
    /// </summary>
    [Range(1, 100_000)]
    public int MaxFailuresAcrossClients { get; set; } = 60;

    /// <summary>Wrong passwords from one client address before it is locked, whatever mailboxes it tried.</summary>
    [Range(1, 10_000)]
    public int MaxFailuresPerIp { get; set; } = 20;

    /// <summary>Failures older than this (with no newer failure) are forgotten.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Upper limit of one lock.</summary>
    public TimeSpan MaxLockout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Sign-in requests per minute from one client address, successful or not (protects the mail server).</summary>
    [Range(1, 100_000)]
    public int MaxAttemptsPerMinutePerIp { get; set; } = 30;

    /// <summary>
    /// Wrong passwords and second-step codes a trusted browser (VIN-338) may give since its last sign-in before it stops being trusted: what a stolen cookie can
    /// buy past the lock of the mailbox as a whole.
    /// </summary>
    [Range(1, 1000)]
    public int MaxFailuresPerTrustedDevice { get; set; } = 10;

    /// <summary>How long a browser stays trusted after its last sign-in; zero switches trusted browsers off.</summary>
    public TimeSpan TrustedDeviceLifetime { get; set; } = TimeSpan.FromDays(180);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Window <= TimeSpan.Zero)
        {
            yield return new ValidationResult("Window must be positive.", [nameof(Window)]);
        }

        if (MaxFailuresAcrossClients < MaxFailuresPerAccount)
        {
            yield return new ValidationResult("MaxFailuresAcrossClients must not be lower than MaxFailuresPerAccount.", [nameof(MaxFailuresAcrossClients)]);
        }

        if (TrustedDeviceLifetime < TimeSpan.Zero)
        {
            yield return new ValidationResult("TrustedDeviceLifetime must not be negative.", [nameof(TrustedDeviceLifetime)]);
        }

        if (MaxLockout < TimeSpan.FromMinutes(1))
        {
            yield return new ValidationResult("MaxLockout must be at least one minute.", [nameof(MaxLockout)]);
        }
    }
}
