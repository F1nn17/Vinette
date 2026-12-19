using Vinette.Api.Configuration;
using Vinette.Core.Settings;

namespace Vinette.Api.Settings;

/// <summary>Which addresses a mailbox may put in «From» (VIN-209): itself, and the addresses of its user that are on an allowed domain.</summary>
public static class SenderIdentity
{
    /// <summary>The part after the last @ (lower case), or empty.</summary>
    public static string DomainOf(string? address)
    {
        var at = address?.LastIndexOf('@') ?? -1;
        return at < 0 ? string.Empty : address![(at + 1)..].Trim().ToLowerInvariant();
    }

    /// <summary>Whether the address is on the domain of the mailbox or on one of the configured domains.</summary>
    public static bool DomainAllowed(string address, string mailbox, IdentityOptions options)
    {
        var domain = DomainOf(address);
        return domain.Length > 0
            && (domain == DomainOf(mailbox) || options.AllowedDomains.Any(d => string.Equals(d?.Trim().TrimStart('@'), domain, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Whether the mailbox may send as <paramref name="address"/> because the administrator delegated it (VIN-228); the address as configured, or null.</summary>
    public static string? DelegatedAddress(string address, string mailbox, IdentityOptions options) =>
        options.Delegations.FirstOrDefault(d => string.Equals(d.Address?.Trim(), address.Trim(), StringComparison.OrdinalIgnoreCase)
            && d.Users.Any(u => Vinette.Core.Mail.MailboxKey.Same(u, mailbox)))?.Address.Trim();

    /// <summary>
    /// The address to send from: the mailbox when <paramref name="requested"/> is empty or the mailbox, otherwise the matching saved address
    /// (its spelling as saved) if its domain is still allowed; null when the user has no such address.
    /// </summary>
    public static string? Resolve(string? requested, string mailbox, UserSettings settings, IdentityOptions options)
    {
        if (string.IsNullOrWhiteSpace(requested) || string.Equals(requested.Trim(), mailbox, StringComparison.OrdinalIgnoreCase))
        {
            return mailbox;
        }

        if (DelegatedAddress(requested, mailbox, options) is { } delegated)
        {
            return delegated;
        }

        var found = settings.Identities.FirstOrDefault(i => string.Equals(i.Address, requested.Trim(), StringComparison.OrdinalIgnoreCase));
        return found is not null && DomainAllowed(found.Address, mailbox, options) ? found.Address : null;
    }
}
