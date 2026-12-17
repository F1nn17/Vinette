using Vinette.Core.Mail;

namespace Vinette.Core.Contacts;

/// <summary>The address book is not there: not set up, or its server could not be reached or turned the sign-in away. Nothing was changed.</summary>
public sealed class ContactsUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The card was changed by someone else since the version the change started from (precondition failed).</summary>
public sealed class ContactChangedException() : Exception("The contact was changed meanwhile.");

/// <summary>What an import did.</summary>
/// <param name="Imported">Cards that are in the book now.</param>
/// <param name="Skipped">Cards that were already there (same UID or same address).</param>
/// <param name="Failed">Cards that are no contact, or that the server did not take.</param>
public sealed record ContactsImported(int Imported, int Skipped, int Failed);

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

    /// <summary>
    /// Puts cards (vCard text from <c>BEGIN:VCARD</c> to <c>END:VCARD</c>) into the address book as they are, photo and other properties included. A card
    /// whose UID or one of whose addresses is already in the book is skipped, so the same file can be imported twice; a card that is no contact is counted as failed.
    /// </summary>
    Task<ContactsImported> ImportAsync(MailCredentials credentials, IReadOnlyList<string> cards, CancellationToken cancellationToken);

    /// <summary>All cards of the book (of one group if <paramref name="group"/> is given) as one vCard file text; read afresh from the server.</summary>
    Task<string> ExportAsync(MailCredentials credentials, string? group, CancellationToken cancellationToken);

    /// <summary>Deletes a contact.</summary>
    Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken);
}
