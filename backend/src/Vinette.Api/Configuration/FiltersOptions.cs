using System.ComponentModel.DataAnnotations;
using Vinette.Core;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Filters" section: the rules, the automatic answer and the forwarding of the users, kept as a Sieve script on the mail server and managed
/// through ManageSieve (VIN-211, VIN-212, ADR-0024). Vinette keeps none of it itself and signs in as the mailbox, with the mailbox's login and password.
/// </summary>
public sealed class FiltersOptions : IValidatableObject
{
    public const string SectionName = "Filters";

    /// <summary>Whether filters are offered. Off by default: the mail server must run ManageSieve (Dovecot Pigeonhole). Not offered in the sign-in-through-the-organization mode (there is no password to sign in with).</summary>
    public bool Enabled { get; set; }

    /// <summary>The ManageSieve server; empty means the host of <c>Imap:Host</c>.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>4190 (the port registered for ManageSieve).</summary>
    [Range(1, 65535)]
    public int Port { get; set; } = 4190;

    /// <summary>StartTls (the usual), Tls for implicit TLS, None only for a development server.</summary>
    public ConnectionSecurity Security { get; set; } = ConnectionSecurity.StartTls;

    /// <summary>How long one call may take (default 15 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Accept any TLS certificate of the server. Dev only (self-signed certificate); keep off in production, otherwise passwords can be intercepted.</summary>
    public bool AllowInvalidCertificate { get; set; }

    /// <summary>
    /// Do not ask whether the certificate of the ManageSieve server was revoked (VIN-353); as <c>Imap:SkipCertificateRevocationCheck</c>, and set apart from it, also
    /// when <see cref="Host"/> is empty: <b>a revoked certificate is accepted</b>. Off by default, and refused with <c>Hardening:Enabled</c> for a server on another machine.
    /// </summary>
    public bool SkipCertificateRevocationCheck { get; set; }

    /// <summary>
    /// Whether users may have their mail sent on to other addresses (the forwarding and the rule action "send a copy"). On by default; an administrator who
    /// does not want mail to leave through Vinette turns it off (the mail server's own rules apply either way).
    /// </summary>
    public bool AllowForwarding { get; set; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (Timeout < TimeSpan.FromSeconds(1) || Timeout > TimeSpan.FromMinutes(2))
        {
            yield return new ValidationResult("Timeout must be between 1 second and 2 minutes.", [nameof(Timeout)]);
        }
    }
}
