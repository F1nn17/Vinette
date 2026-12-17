using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Contacts" section: the address book of the users, kept on a CardDAV server of the administrator (VIN-223, ADR-0023). Vinette keeps no
/// contacts of its own and signs in to the server as the mailbox, with the mailbox's login and password (so the CardDAV server must accept them, as
/// Dovecot does: Radicale, SOGo and Nextcloud can be set up so).
/// </summary>
public sealed class ContactsOptions : IValidatableObject
{
    public const string SectionName = "Contacts";

    /// <summary>Whether the address book is offered. Off by default: it needs the server below. Not offered in the sign-in-through-the-organization mode (there is no password to sign in with).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The address of the CardDAV server. May be the address book itself, the home of the user's address books, or the server's root; Vinette finds
    /// the address book from it (RFC 6764 / 6352). <c>{user}</c> is replaced by the mailbox address (percent-encoded), for servers that put the user
    /// in the path (Radicale: <c>https://dav.example.org/{user}/</c>). Must be https, except to this machine. Redirects are not followed, and an
    /// address the server gives that is on another host is refused.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>How long one call to the server may take (default 15 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The most contacts read from one address book (default 5000); the rest are left out.</summary>
    [Range(1, 50_000)]
    public int MaxContacts { get; set; } = 5000;

    /// <summary>How long the list of a mailbox is remembered, in seconds (default 60). Changes made in Vinette show at once; those made elsewhere within this time.</summary>
    [Range(0, 3600)]
    public int CacheSeconds { get; set; } = 60;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        // {user} stands for text in the path; the rest must be an address.
        var probe = (Url ?? string.Empty).Replace("{user}", "user", StringComparison.Ordinal);
        if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            yield return new ValidationResult("Url must be an https address without a user name (http only to this machine).", [nameof(Url)]);
        }

        if (Timeout < TimeSpan.FromSeconds(1) || Timeout > TimeSpan.FromMinutes(2))
        {
            yield return new ValidationResult("Timeout must be between 1 second and 2 minutes.", [nameof(Timeout)]);
        }
    }
}
