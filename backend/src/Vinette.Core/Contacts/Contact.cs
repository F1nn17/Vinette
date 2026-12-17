namespace Vinette.Core.Contacts;

/// <summary>An e-mail address of a contact, with what kind it is.</summary>
/// <param name="Value">The address.</param>
/// <param name="Type"><c>work</c>, <c>home</c> or <c>other</c>; null when the card does not say.</param>
public sealed record ContactEmail(string Value, string? Type = null);

/// <summary>A phone number of a contact, with what kind it is.</summary>
/// <param name="Value">The number as written.</param>
/// <param name="Type"><c>work</c>, <c>home</c>, <c>cell</c>, <c>fax</c> or <c>other</c>; null when the card does not say.</param>
public sealed record ContactPhone(string Value, string? Type = null);

/// <summary>A person or an organization in the address book (VIN-223, ADR-0023).</summary>
/// <param name="Id">The name of the card in the address book (<c>{uid}.vcf</c>); how a contact is addressed in the API.</param>
/// <param name="ETag">The version of the card on the CardDAV server; a change must name the version it started from.</param>
/// <param name="Uid">The UID of the card.</param>
/// <param name="Name">The name to show (vCard <c>FN</c>).</param>
/// <param name="Emails">The addresses.</param>
/// <param name="Phones">The numbers.</param>
/// <param name="Organization">The company, if any.</param>
/// <param name="Note">A free note.</param>
/// <param name="Groups">The groups the contact belongs to (vCard <c>CATEGORIES</c>).</param>
public sealed record Contact(
    string Id,
    string? ETag,
    string Uid,
    string Name,
    IReadOnlyList<ContactEmail> Emails,
    IReadOnlyList<ContactPhone> Phones,
    string Organization,
    string Note,
    IReadOnlyList<string> Groups);

/// <summary>What a user writes when making or changing a contact (the rest of the card, which Vinette does not show, is kept as it was).</summary>
public sealed record ContactInput(
    string Name,
    IReadOnlyList<ContactEmail> Emails,
    IReadOnlyList<ContactPhone> Phones,
    string Organization,
    string Note,
    IReadOnlyList<string> Groups)
{
    /// <summary>The most addresses, numbers and groups one contact can have.</summary>
    public const int MaxItems = 20;

    /// <summary>The longest name, company, address, number and group, in UTF-16 units.</summary>
    public const int MaxTextLength = 200;

    /// <summary>The longest note, in UTF-16 units.</summary>
    public const int MaxNoteLength = 4000;

    /// <summary>Whether the input can be kept: sizes, no control characters (but line breaks in the note), a name, a plain address in every address.</summary>
    public bool IsValid(out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxTextLength || HasControl(Name))
        {
            problem = $"A contact needs a name of 1 to {MaxTextLength} characters without control characters.";
        }
        else if (Emails.Count > MaxItems || Phones.Count > MaxItems || Groups.Count > MaxItems)
        {
            problem = $"At most {MaxItems} addresses, numbers and groups can be kept.";
        }
        else if (Emails.Any(e => !Settings.UserSettings.IsAddress(e.Value) || !KnownType(e.Type, "work", "home", "other")))
        {
            problem = "An address of a contact must be an address (name@domain) without spaces; its kind is work, home or other.";
        }
        else if (Phones.Any(p => string.IsNullOrWhiteSpace(p.Value) || p.Value.Length > MaxTextLength || HasControl(p.Value) || !KnownType(p.Type, "work", "home", "cell", "fax", "other")))
        {
            problem = "A phone number must be text of 1 to 200 characters; its kind is work, home, cell, fax or other.";
        }
        else if (Organization.Length > MaxTextLength || HasControl(Organization))
        {
            problem = $"The company can have at most {MaxTextLength} characters, without control characters.";
        }
        else if (Note.Length > MaxNoteLength || Note.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
        {
            problem = $"The note can have at most {MaxNoteLength} characters, without control characters other than line breaks.";
        }
        else if (Groups.Any(g => string.IsNullOrWhiteSpace(g) || g.Length > MaxTextLength || HasControl(g)))
        {
            problem = $"A group name must be text of 1 to {MaxTextLength} characters.";
        }

        return problem is null;
    }

    private static bool HasControl(string text) => text.Any(char.IsControl);

    private static bool KnownType(string? type, params string[] known) => type is null || known.Contains(type, StringComparer.Ordinal);
}
