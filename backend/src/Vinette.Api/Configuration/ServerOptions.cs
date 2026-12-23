using System.ComponentModel.DataAnnotations;
using Vinette.Core;

namespace Vinette.Api.Configuration;

public sealed class ImapOptions : IValidatableObject
{
    public const string SectionName = "Imap";

    [Required]
    public string Host { get; set; } = "localhost";

    [Range(1, 65535)]
    public int Port { get; set; } = 993;

    public ConnectionSecurity Security { get; set; } = ConnectionSecurity.Tls;

    /// <summary>
    /// Limit for connecting and for every reply of the mail server. Must exceed Dovecot's delay for failed logins
    /// (up to ~15 s when many failures come from one address), or a wrong password looks like an outage.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A mail connection that nobody has used for this long is closed to free the mail server; the next request of the
    /// user opens a new one. Shorter than <c>Session:IdleTimeout</c> makes sense: signed-in users with no activity should not hold connections.
    /// </summary>
    public TimeSpan ConnectionIdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether the mail server tells logins apart by case (<c>Bob</c> and <c>bob</c> are two mailboxes). Off, the usual case (Dovecot lower-cases the login), the
    /// letters A-Z of a login are made lower case and the two are one mailbox here too. Turn it on only for a server that really has both, otherwise one of them
    /// would be shown the other's settings, files and queue. Only A-Z are ever folded: no other character makes two logins one.
    /// </summary>
    public bool CaseSensitiveLogins { get; set; }

    /// <summary>Open mail connections of one mailbox (one per signed-in browser or device). Further requests wait, then fail with "busy".</summary>
    [Range(1, 1000)]
    public int MaxConnectionsPerUser { get; set; } = 5;

    /// <summary>Open mail connections of the whole application, or of all instances together when <c>Shared:Store</c> is Redis; keep it below what the mail server allows from one address.</summary>
    [Range(1, 100000)]
    public int MaxConnections { get; set; } = 200;

    /// <summary>
    /// Connections opened at the same moment only to check a password (a sign-in, connecting another mailbox), per instance. They are short, and the limits above do not count
    /// them: this is what keeps a crowd of sign-ins from opening as many connections as people come, on top of the open ones (VIN-292). A sign-in that finds no place within
    /// <see cref="ConnectionWaitTimeout"/> is answered with 503 <c>mail_busy</c> and <c>Retry-After</c>, and nothing is opened. With several instances the worst case is this number
    /// times the instances.
    /// </summary>
    [Range(1, 10000)]
    public int MaxConcurrentSignIns { get; set; } = 32;

    /// <summary>
    /// The biggest mail, in bytes, that is loaded to be shown or to have an attachment downloaded: the application takes a mail
    /// apart in memory, so this bounds what one request can use. A bigger mail is refused without being downloaded (the
    /// user sees "too large to be shown"). Raise it only if your mail server accepts bigger mails and the application has
    /// memory for them.
    /// </summary>
    [Range(1_000_000L, 512_000_000L)]
    public long MaxViewableMessageBytes { get; set; } = Vinette.Core.Mail.MessageLimits.MaxViewableBytes;

    /// <summary>How long a request waits for a free connection place before it is answered with 503 and Retry-After.</summary>
    public TimeSpan ConnectionWaitTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long one mail connection is reused, however busy it is; the next request then opens a new one and signs in again with the saved password.
    /// That is how a changed mailbox password reaches sessions that are still open (the web session ends the moment the server refuses the password).
    /// Zero turns the limit off.
    /// </summary>
    public TimeSpan MaxConnectionAge { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Accept any TLS certificate of the mail server of <see cref="Host"/>, not of other servers of <c>Accounts:Servers</c> (VIN-355). Dev only (self-signed certificate); keep off in production,
    /// otherwise passwords can be intercepted.
    /// </summary>
    public bool AllowInvalidCertificate { get; set; }

    /// <summary>
    /// Do not ask whether the certificate of the mail server was revoked (VIN-349): for a certificate of an organization's own authority that publishes neither
    /// CRL nor OCSP, which is otherwise refused. Chain, name and dates are checked as before; <b>a revoked certificate is accepted</b>. Applies to
    /// <see cref="Host"/> only, not to other servers of <c>Accounts:Servers</c>. Off by default, and refused with <c>Hardening:Enabled</c> for a server on another machine.
    /// </summary>
    public bool SkipCertificateRevocationCheck { get; set; }

    /// <summary>
    /// How often the connection that follows the inbox (IDLE) ends its wait and starts a new one: mail servers drop an IDLE that
    /// lasts too long (RFC 2177: 29 minutes). Keep it below that.
    /// </summary>
    public TimeSpan IdleRestart { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>How long the connection that follows a mailbox stays open after the last browser that listened to it has gone.</summary>
    public TimeSpan IdleGrace { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Connections that follow mailboxes, in the whole application (one per mailbox, whatever the number of browsers; shared by all instances with Redis); keep it with <see cref="MaxConnections"/> below what the mail server allows.</summary>
    [Range(1, 100000)]
    public int MaxIdleConnections { get; set; } = 200;

    /// <summary>
    /// How often the connection that follows the inbox also asks about the other folders the user wants to be told about (VIN-337): one question per
    /// folder, at most ten. No further connection is opened.
    /// </summary>
    public TimeSpan FolderCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (IdleRestart <= TimeSpan.Zero || IdleRestart > TimeSpan.FromMinutes(29))
        {
            yield return new ValidationResult("IdleRestart must be positive and at most 29 minutes.", [nameof(IdleRestart)]);
        }

        if (IdleGrace < TimeSpan.Zero)
        {
            yield return new ValidationResult("IdleGrace must not be negative.", [nameof(IdleGrace)]);
        }

        if (FolderCheckInterval < TimeSpan.FromSeconds(5) || FolderCheckInterval > TimeSpan.FromMinutes(29))
        {
            yield return new ValidationResult("FolderCheckInterval must be from 5 seconds to 29 minutes.", [nameof(FolderCheckInterval)]);
        }

        if (Timeout <= TimeSpan.Zero)
        {
            yield return new ValidationResult("Timeout must be positive.", [nameof(Timeout)]);
        }

        if (ConnectionWaitTimeout <= TimeSpan.Zero)
        {
            yield return new ValidationResult("ConnectionWaitTimeout must be positive.", [nameof(ConnectionWaitTimeout)]);
        }

        if (MaxConnectionAge < TimeSpan.Zero)
        {
            yield return new ValidationResult("MaxConnectionAge must not be negative (zero turns the limit off).", [nameof(MaxConnectionAge)]);
        }

        if (ConnectionIdleTimeout <= TimeSpan.Zero)
        {
            yield return new ValidationResult("ConnectionIdleTimeout must be positive.", [nameof(ConnectionIdleTimeout)]);
        }
    }
}

/// <summary>The mail server's submission service, where mail is handed in to be sent (signed in with the user's own address and password).</summary>
public sealed class SmtpOptions : IValidatableObject
{
    public const string SectionName = "Smtp";

    [Required]
    public string Host { get; set; } = "localhost";

    /// <summary>587 with <see cref="ConnectionSecurity.StartTls"/>, or 465 with <see cref="ConnectionSecurity.Tls"/>.</summary>
    [Range(1, 65535)]
    public int Port { get; set; } = 587;

    public ConnectionSecurity Security { get; set; } = ConnectionSecurity.StartTls;

    /// <summary>Limit for connecting and for every reply of the submission service.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Accept any TLS certificate of the submission service of <see cref="Host"/>, not of other servers of <c>Accounts:Servers</c> (VIN-355). Dev only (self-signed certificate); keep off in production,
    /// otherwise passwords can be intercepted.
    /// </summary>
    public bool AllowInvalidCertificate { get; set; }

    /// <summary>
    /// Do not ask whether the certificate of the submission service was revoked (VIN-349); as <c>Imap:SkipCertificateRevocationCheck</c>, and set apart from it:
    /// <b>a revoked certificate is accepted</b>. Applies to <see cref="Host"/> only. Off by default, and refused with <c>Hardening:Enabled</c> for a server on another machine.
    /// </summary>
    public bool SkipCertificateRevocationCheck { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Timeout <= TimeSpan.Zero)
        {
            yield return new ValidationResult("Timeout must be positive.", [nameof(Timeout)]);
        }
    }
}
