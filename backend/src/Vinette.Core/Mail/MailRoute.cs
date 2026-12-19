namespace Vinette.Core.Mail;

/// <summary>
/// Where the mailbox of an extra account lives (VIN-247, ADR-0028): the servers of one entry of the administrator's list <c>Accounts:Servers</c>.
/// Plain data; it never comes from the user. A request with a route reaches only these hosts.
/// </summary>
public sealed record MailRoute(
    string ServerId,
    string ImapHost,
    int ImapPort,
    ConnectionSecurity ImapSecurity,
    string SmtpHost,
    int SmtpPort,
    ConnectionSecurity SmtpSecurity);
