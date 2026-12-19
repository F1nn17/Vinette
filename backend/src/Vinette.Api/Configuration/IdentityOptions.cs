namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Identities" section: which addresses a user may add as «From» besides the mailbox itself (VIN-209). Vinette only checks the domain;
/// whether the mail server lets the mailbox send as that address stays the mail server's decision (Postfix <c>smtpd_sender_login_maps</c>).
/// </summary>
public sealed class IdentityOptions : System.ComponentModel.DataAnnotations.IValidatableObject
{
    public const string SectionName = "Identities";

    /// <summary>
    /// The domains whose addresses may be added. Empty (the default) means only the domain of the mailbox itself. Add the domains of the
    /// organization when aliases live on more than one.
    /// </summary>
    public List<string> AllowedDomains { get; set; } = [];

    /// <summary>
    /// Delegation (VIN-228): addresses of shared mailboxes (a team box, <c>support@example.org</c>) and the mailboxes that may send «on behalf of» them
    /// without saving the address first. The administrator decides who may; the mail server must allow it too (<c>smtpd_sender_login_maps</c>). Every such
    /// send is written to the audit log with the address it was sent from.
    /// </summary>
    public List<DelegationRule> Delegations { get; set; } = [];

    /// <summary>
    /// What an extra account (VIN-247) gets: neither the delegations nor the extra domains. They are the organization's for its own mailboxes; an account on
    /// another server may send as itself and as the addresses on its own domain, and nothing the administrator granted to somebody else's login.
    /// </summary>
    public IdentityOptions WithoutDelegations() => new();

    public IEnumerable<System.ComponentModel.DataAnnotations.ValidationResult> Validate(System.ComponentModel.DataAnnotations.ValidationContext validationContext)
    {
        foreach (var rule in Delegations)
        {
            if (string.IsNullOrWhiteSpace(rule.Address) || rule.Address.Count(c => c == '@') != 1 || rule.Address.StartsWith('@') || rule.Address.EndsWith('@') || rule.Address.Any(char.IsWhiteSpace))
            {
                yield return new System.ComponentModel.DataAnnotations.ValidationResult("A delegation needs the address of the shared mailbox.", [nameof(Delegations)]);
            }

            if (rule.Users is not { Count: > 0 } || rule.Users.Any(string.IsNullOrWhiteSpace))
            {
                yield return new System.ComponentModel.DataAnnotations.ValidationResult("A delegation needs at least one mailbox that may send as the shared one.", [nameof(Delegations)]);
            }
        }
    }
}

/// <summary>One shared address and the mailboxes that may send as it.</summary>
public sealed class DelegationRule
{
    /// <summary>The address to send from.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>The mailboxes (logins) that may use it.</summary>
    public List<string> Users { get; set; } = [];
}
