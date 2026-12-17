using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Sessions;
using Vinette.Core.Contacts;
using Vinette.Core.Mail;

namespace Vinette.Api.Contacts;

/// <summary>An e-mail address of a contact.</summary>
/// <param name="Value">The address.</param>
/// <param name="Type"><c>work</c>, <c>home</c> or <c>other</c>; absent if not said.</param>
public sealed record ContactEmailDto(string Value, string? Type);

/// <summary>A phone number of a contact.</summary>
/// <param name="Value">The number.</param>
/// <param name="Type"><c>work</c>, <c>home</c>, <c>cell</c>, <c>fax</c> or <c>other</c>; absent if not said.</param>
public sealed record ContactPhoneDto(string Value, string? Type);

/// <summary>A contact.</summary>
/// <param name="Id">How the contact is addressed in the API.</param>
/// <param name="ETag">The version of the card; send it back with a change or a deletion so that a change made meanwhile is not overwritten.</param>
/// <param name="Name">The name to show.</param>
/// <param name="Emails">The addresses.</param>
/// <param name="Phones">The numbers.</param>
/// <param name="Organization">The company.</param>
/// <param name="Note">The note.</param>
/// <param name="Groups">The groups the contact belongs to.</param>
public sealed record ContactDto(string Id, string? ETag, string Name, IReadOnlyList<ContactEmailDto> Emails, IReadOnlyList<ContactPhoneDto> Phones, string Organization, string Note, IReadOnlyList<string> Groups);

/// <summary>What a user writes for a contact.</summary>
/// <param name="Name">The name (required).</param>
/// <param name="Emails">The addresses (each must be an address).</param>
/// <param name="Phones">The numbers.</param>
/// <param name="Organization">The company.</param>
/// <param name="Note">The note.</param>
/// <param name="Groups">The groups.</param>
/// <param name="ETag">For a change: the <c>etag</c> of the contact it started from; absent changes whatever version is there.</param>
public sealed record ContactBody(string? Name, List<ContactEmailDto>? Emails, List<ContactPhoneDto>? Phones, string? Organization, string? Note, List<string>? Groups, string? ETag = null);

/// <summary>A <c>.vcf</c> file to import.</summary>
/// <param name="VCard">The text of the file: one or more vCards.</param>
public sealed record ContactsImportBody(string? VCard);

/// <summary>What an import did.</summary>
/// <param name="Imported">Contacts added.</param>
/// <param name="Skipped">Cards that were already in the book (same UID or address).</param>
/// <param name="Failed">Cards that are no contact or that the server did not take.</param>
public sealed record ContactsImportResponse(int Imported, int Skipped, int Failed);

/// <summary>A page of the address book.</summary>
/// <param name="Items">The contacts of this page, by name.</param>
/// <param name="Total">How many contacts match (before the page is cut).</param>
/// <param name="Groups">All the groups of the address book, sorted.</param>
public sealed record ContactListResponse(IReadOnlyList<ContactDto> Items, int Total, IReadOnlyList<string> Groups);

/// <summary>
/// The address book (VIN-223, ADR-0023): <c>GET/POST /contacts</c>, <c>GET/PUT/DELETE /contacts/{id}</c>. The contacts live on the administrator's CardDAV
/// server; where it is not set up, or in the sign-in-through-the-organization mode, every call is 404 <c>contacts_disabled</c>. 503
/// <c>contacts_unavailable</c> when the server cannot be reached or does not take the mailbox's login; 409 <c>contact_changed</c> when the card was changed
/// since the version a change started from.
/// </summary>
public static class ContactsEndpoints
{
    /// <summary>The most contacts one page holds, and how many it holds when <c>limit</c> is absent.</summary>
    public const int MaxLimit = 500;

    public const int DefaultLimit = 100;

    public static IEndpointRouteBuilder MapContacts(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/contacts").WithTags("Contacts");
        group.MapGet("/", ListAsync).WithName("ListContacts").Produces<ContactListResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPost("/", CreateAsync).WithName("CreateContact").Produces<ContactDto>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPost("/import", ImportAsync).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxImportBytes)).WithName("ImportContacts").Produces<ContactsImportResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status413PayloadTooLarge).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapGet("/export", ExportAsync).WithName("ExportContacts").Produces(StatusCodes.Status200OK, contentType: "text/vcard").ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapGet("/{id}", GetAsync).WithName("GetContact").Produces<ContactDto>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPut("/{id}", UpdateAsync).WithName("UpdateContact").Produces<ContactDto>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapDelete("/{id}", DeleteAsync).WithName("DeleteContact").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>The largest <c>.vcf</c> text an import takes, in bytes of the request.</summary>
    public const int MaxImportBytes = 12 * 1024 * 1024;

    /// <summary>
    /// Imports the cards of a <c>.vcf</c> file (<c>{"vCard": "..."}</c>, up to 12 MB and 2000 cards): cards already in the book (same UID or address) are
    /// skipped, so the same file can be imported twice. 413 for a file that is too big, 400 for one without a card.
    /// </summary>
    private static async Task<IResult> ImportAsync(ContactsImportBody body, HttpContext http, SessionService sessions, IContactBook book, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        var cards = VCardCodec.SplitCards(body.VCard ?? string.Empty);
        if (cards.Count == 0)
        {
            return Problem(StatusCodes.Status400BadRequest, "The file holds no contact (a vCard file starts with BEGIN:VCARD).", ErrorCodes.BadRequest);
        }

        if (cards.Count > VCardCodec.MaxImportCards)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, $"At most {VCardCodec.MaxImportCards} contacts can be imported at once. Split the file.", ErrorCodes.PayloadTooLarge);
        }

        try
        {
            var result = await book.ImportAsync(credentials, cards, cancellationToken);
            audit.Record(new Vinette.Api.Audit.AuditEvent("contact.import", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["imported"] = result.Imported.ToString(System.Globalization.CultureInfo.InvariantCulture), ["skipped"] = result.Skipped.ToString(System.Globalization.CultureInfo.InvariantCulture), ["failed"] = result.Failed.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
            return Results.Ok(new ContactsImportResponse(result.Imported, result.Skipped, result.Failed));
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }
    }

    /// <summary>The whole book (or one <c>group</c>) as one <c>.vcf</c> file, sent as a download, never shown inline.</summary>
    private static async Task<IResult> ExportAsync(string? group, HttpContext http, SessionService sessions, IContactBook book, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if ((group?.Length ?? 0) > 200)
        {
            return Problem(StatusCodes.Status400BadRequest, "group can have at most 200 characters.", ErrorCodes.BadRequest);
        }

        try
        {
            var text = await book.ExportAsync(credentials, group, cancellationToken);
            audit.Record(new Vinette.Api.Audit.AuditEvent("contact.export", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(text), "text/vcard; charset=utf-8", "contacts.vcf");
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }
    }

    internal static ContactDto ToDto(Contact c) =>
        new(c.Id, c.ETag, c.Name, [.. c.Emails.Select(e => new ContactEmailDto(e.Value, NullIfEmpty(e.Type)))], [.. c.Phones.Select(p => new ContactPhoneDto(p.Value, NullIfEmpty(p.Type)))], c.Organization, c.Note, c.Groups);

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>Whether the call can be served here: set up, and a sign-in that has a password to sign in to the address book with.</summary>
    private static IResult? Disabled(IContactBook book, MailCredentials credentials) =>
        book.Enabled && credentials.Kind == MailAuthKind.Password
            ? null
            : Problem(StatusCodes.Status404NotFound, "The address book is not available here.", ErrorCodes.ContactsDisabled);

    private static IResult Unavailable() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "The address book cannot be reached now. Try again later.", ErrorCodes.ContactsUnavailable);

    private static bool ValidId(string id) => id.Length is > 0 and <= 200 && id is not ("." or "..") && !id.Contains('/', StringComparison.Ordinal) && !id.Contains('\\', StringComparison.Ordinal) && !id.Any(char.IsControl);

    private static ContactInput? ToInput(ContactBody body, out string? problem)
    {
        var input = new ContactInput(
            (body.Name ?? string.Empty).Trim(),
            [.. (body.Emails ?? []).Select(e => new ContactEmail((e.Value ?? string.Empty).Trim(), string.IsNullOrEmpty(e.Type) ? null : e.Type))],
            [.. (body.Phones ?? []).Select(p => new ContactPhone((p.Value ?? string.Empty).Trim(), string.IsNullOrEmpty(p.Type) ? null : p.Type))],
            (body.Organization ?? string.Empty).Trim(),
            body.Note ?? string.Empty,
            [.. (body.Groups ?? []).Select(g => (g ?? string.Empty).Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase)]);
        return input.IsValid(out problem) ? input : null;
    }

    /// <summary>
    /// The contacts by name. <c>q</c> keeps those whose name, company, address or number holds the text (any case); <c>group</c> those in that group;
    /// <c>limit</c> (1 to 500, 100 if absent) and <c>offset</c> cut a page.
    /// </summary>
    private static async Task<IResult> ListAsync(string? q, string? group, int? limit, int? offset, HttpContext http, SessionService sessions, IContactBook book, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        var count = limit ?? DefaultLimit;
        if (count is < 1 or > MaxLimit || offset is < 0 || (q?.Length ?? 0) > 200 || (group?.Length ?? 0) > 200)
        {
            return Problem(StatusCodes.Status400BadRequest, $"limit must be 1 to {MaxLimit}, offset 0 or more, q and group at most 200 characters.", ErrorCodes.BadRequest);
        }

        IReadOnlyList<Contact> all;
        try
        {
            all = await book.ListAsync(credentials, cancellationToken);
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }

        var matching = all.Where(c => Matches(c, q) && (string.IsNullOrEmpty(group) || c.Groups.Contains(group, StringComparer.CurrentCultureIgnoreCase))).ToList();
        var groups = all.SelectMany(c => c.Groups).Distinct(StringComparer.CurrentCultureIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        return Results.Ok(new ContactListResponse([.. matching.Skip(offset ?? 0).Take(count).Select(ToDto)], matching.Count, groups));
    }

    internal static bool Matches(Contact c, string? q)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return true;
        }

        var text = q.Trim();
        return Has(c.Name, text) || Has(c.Organization, text) || c.Emails.Any(e => Has(e.Value, text)) || c.Phones.Any(p => Has(p.Value, text));
    }

    private static bool Has(string haystack, string needle) => haystack.Contains(needle, StringComparison.CurrentCultureIgnoreCase);

    private static async Task<IResult> GetAsync(string id, HttpContext http, SessionService sessions, IContactBook book, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (!ValidId(id))
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such contact.", ErrorCodes.NotFound);
        }

        try
        {
            return Results.Ok(ToDto(await book.GetAsync(credentials, id, cancellationToken)));
        }
        catch (ContactNotFoundException)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such contact.", ErrorCodes.NotFound);
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> CreateAsync(ContactBody body, HttpContext http, SessionService sessions, IContactBook book, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (ToInput(body, out var problem) is not { } input)
        {
            return Problem(StatusCodes.Status400BadRequest, problem!, ErrorCodes.BadRequest);
        }

        try
        {
            var made = await book.CreateAsync(credentials, input, cancellationToken);
            audit.Record(new Vinette.Api.Audit.AuditEvent("contact.create", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return Results.Created($"/api/v1/contacts/{Uri.EscapeDataString(made.Id)}", ToDto(made));
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> UpdateAsync(string id, ContactBody body, HttpContext http, SessionService sessions, IContactBook book, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (!ValidId(id))
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such contact.", ErrorCodes.NotFound);
        }

        if (ToInput(body, out var problem) is not { } input)
        {
            return Problem(StatusCodes.Status400BadRequest, problem!, ErrorCodes.BadRequest);
        }

        try
        {
            var changed = await book.UpdateAsync(credentials, id, input, string.IsNullOrEmpty(body.ETag) ? null : body.ETag, cancellationToken);
            audit.Record(new Vinette.Api.Audit.AuditEvent("contact.update", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return Results.Ok(ToDto(changed));
        }
        catch (ContactNotFoundException)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such contact.", ErrorCodes.NotFound);
        }
        catch (ContactChangedException)
        {
            return Problem(StatusCodes.Status409Conflict, "The contact was changed meanwhile. Open it again.", ErrorCodes.ContactChanged);
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> DeleteAsync(string id, string? etag, HttpContext http, SessionService sessions, IContactBook book, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (!ValidId(id))
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such contact.", ErrorCodes.NotFound);
        }

        try
        {
            await book.DeleteAsync(credentials, id, string.IsNullOrEmpty(etag) ? null : etag, cancellationToken);
            audit.Record(new Vinette.Api.Audit.AuditEvent("contact.delete", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return Results.NoContent();
        }
        catch (ContactNotFoundException)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such contact.", ErrorCodes.NotFound);
        }
        catch (ContactChangedException)
        {
            return Problem(StatusCodes.Status409Conflict, "The contact was changed meanwhile. Open it again.", ErrorCodes.ContactChanged);
        }
        catch (ContactsUnavailableException)
        {
            return Unavailable();
        }
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
