using Vinette.Core.Mail;

namespace Vinette.Core.Contacts;

/// <summary>The address book is not there: not set up, or its server could not be reached or turned the sign-in away. Nothing was changed.</summary>
public sealed class ContactsUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The card was changed by someone else since the version the change started from (precondition failed).</summary>
public sealed class ContactChangedException() : Exception("The contact was changed meanwhile.");

/// <summary>The contact is not in the address book.</summary>
public sealed class ContactNotFoundException() : Exception("There is no such contact.");

/// <summary>
/// The address book of a mailbox, kept on a CardDAV server of the administrator (ADR-0023). Vinette keeps no contacts of its own. All calls are made
/// as the signed-in mailbox.
/// </summary>
public interface IContactBook
{
    /// <summary>Whether the address book is set up on this installation.</summary>
    bool Enabled { get; }

    /// <summary>All contacts, by name (at most <c>Contacts:MaxContacts</c>; remembered for a short while).</summary>
    Task<IReadOnlyList<Contact>> ListAsync(MailCredentials credentials, CancellationToken cancellationToken);

    /// <summary>One contact.</summary>
    /// <exception cref="ContactNotFoundException">There is none with this id.</exception>
    Task<Contact> GetAsync(MailCredentials credentials, string id, CancellationToken cancellationToken);

    /// <summary>Makes a contact.</summary>
    Task<Contact> CreateAsync(MailCredentials credentials, ContactInput input, CancellationToken cancellationToken);

    /// <summary>Changes a contact; what the card holds besides the fields of <see cref="ContactInput"/> (photo, birthday, other properties) stays.</summary>
    /// <param name="etag">The version the change started from; null changes whatever version is there.</param>
    /// <exception cref="ContactChangedException">The card is no longer at <paramref name="etag"/>.</exception>
    Task<Contact> UpdateAsync(MailCredentials credentials, string id, ContactInput input, string? etag, CancellationToken cancellationToken);

    /// <summary>Deletes a contact.</summary>
    Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken);
}
