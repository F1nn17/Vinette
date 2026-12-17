namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Identities" section: which addresses a user may add as «From» besides the mailbox itself (VIN-209). Vinette only checks the domain;
/// whether the mail server lets the mailbox send as that address stays the mail server's decision (Postfix <c>smtpd_sender_login_maps</c>).
/// </summary>
public sealed class IdentityOptions
{
    public const string SectionName = "Identities";

    /// <summary>
    /// The domains whose addresses may be added. Empty (the default) means only the domain of the mailbox itself. Add the domains of the
    /// organization when aliases live on more than one.
    /// </summary>
    public List<string> AllowedDomains { get; set; } = [];
}
