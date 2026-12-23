using Vinette.Core;

namespace Vinette.Mail;

/// <summary>How to reach the IMAP server. Plain data: Vinette.Api maps its validated options onto it.</summary>
/// <param name="Host">Server name; certificate validation checks it.</param>
/// <param name="Port">993 for implicit TLS, 143 for STARTTLS.</param>
/// <param name="Security">Tls = implicit TLS, StartTls = mandatory STARTTLS, None = plain (dev only).</param>
/// <param name="Timeout">Limit for connecting and for every server reply.</param>
/// <param name="AllowInvalidCertificate">
/// Accept any server certificate. Off by default; for a dev server with a self-signed certificate only.
/// </param>
/// <param name="SharedNamespaces">List the folders of the "other users" and "shared" namespaces next to the user's own (VIN-228, <c>SharedMailboxes:Enabled</c>).</param>
/// <param name="SkipCertificateRevocationCheck">
/// Do not ask whether the certificate was revoked (VIN-349), for an authority of one's own that publishes neither CRL nor OCSP. Chain, name and dates are checked all the same; a revoked certificate is accepted. Off by default.
/// </param>
/// <param name="MaxViewableMessageBytes">The biggest mail that is loaded to be shown; a bigger one is refused without being downloaded.</param>
public sealed record ImapConnectionSettings(
    string Host,
    int Port,
    ConnectionSecurity Security,
    TimeSpan Timeout,
    bool AllowInvalidCertificate = false,
    long MaxViewableMessageBytes = Vinette.Core.Mail.MessageLimits.MaxViewableBytes,
    bool SharedNamespaces = false,
    bool SkipCertificateRevocationCheck = false);
