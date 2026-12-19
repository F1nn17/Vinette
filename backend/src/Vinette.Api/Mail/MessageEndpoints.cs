using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Mail.Images;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Mail;

/// <summary>An attached file of a message.</summary>
/// <param name="PartId">The part's address in the message (<c>1.2.1</c>); used to download it.</param>
/// <param name="FileName">A safe plain file name.</param>
/// <param name="ContentType">The type the sender declared; untrusted.</param>
/// <param name="Size">The size in bytes after decoding.</param>
/// <param name="IsMessage">An attached mail.</param>
public sealed record AttachmentDto(string PartId, string FileName, string ContentType, long Size, bool IsMessage);

/// <summary>A message opened for reading.</summary>
/// <param name="Id">The message's identifier.</param>
/// <param name="Subject">The subject; empty if none.</param>
/// <param name="From">The sender; absent if none.</param>
/// <param name="To">All recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="ReplyTo">Where the sender asks answers to go (the Reply-To line); empty if not asked. An answer goes there, not to the sender, so the reader is shown it.</param>
/// <param name="Date">When the message was written; absent if the mail has no readable date.</param>
/// <param name="Seen">Read.</param>
/// <param name="Flagged">Marked with a flag.</param>
/// <param name="Answered">Replied to.</param>
/// <param name="Draft">A draft.</param>
/// <param name="Labels">The message's labels.</param>
/// <param name="BodyFormat"><c>html</c>: the sender's HTML, cleaned; <c>text</c>: the plain text made into HTML with links; <c>empty</c>: the mail has no body.</param>
/// <param name="Body">The body as HTML that is safe for a sandboxed frame; empty for <c>empty</c>. External pictures are already taken out.</param>
/// <param name="BlockedExternalResources">How many external loads (pictures, backgrounds) were taken out of the body; more than zero means "show images" has something to show.</param>
/// <param name="Truncated">The body was cut because the mail is very long.</param>
/// <param name="CanShowFull">The body was cut and asking again with <c>full=true</c> shows more of it.</param>
/// <param name="CanShowImages">The body asks for pictures from the web, they are not loaded, and asking again with <c>images=true</c> loads them (the application fetches them itself).</param>
/// <param name="HasExternalImages">The body takes pictures from the web (whether or not they are shown); the reader can then be offered to trust the sender.</param>
/// <param name="ImagesTrusted">The reader chose to always show the pictures of this sender (they are loaded without asking when the sender check says "verified").</param>
/// <param name="ImagesShown">How many of the pictures from the web were loaded into the body (only after <c>images=true</c>).</param>
/// <param name="Sender">What our mail server's checks say about the sender.</param>
/// <param name="Attachments">The attached files.</param>
/// <param name="Unsubscribe">How the reader can leave the mailing list the message came from, if it says so (<c>POST /messages/{id}/unsubscribe</c>); absent for other mail.</param>
/// <param name="Invitation">The meeting the message speaks of (an <c>iCalendar</c> part), if it holds one (<c>POST /messages/{id}/invitation</c> answers it); absent for other mail.</param>
/// <param name="Pgp"><c>encrypted</c> or <c>signed</c> if the message holds an OpenPGP part, <c>smime-encrypted</c> if it is an S/MIME envelope (<c>GET /messages/{id}/pgp</c> hands it over; the browser opens it); absent otherwise.</param>
/// <param name="Signature">The check of the S/MIME signature of the message, if the administrator turned the check on and the message is signed that way; absent otherwise.</param>
/// <param name="ReceiptRequested">The sender asks for a read receipt and the reader has not answered yet: the reader is asked (<c>POST /messages/{id}/receipt</c>); nothing is sent unless the reader says so.</param>
public sealed record MessageDetailDto(
    string Id,
    string Subject,
    AddressDto? From,
    IReadOnlyList<AddressDto> To,
    IReadOnlyList<AddressDto> Cc,
    IReadOnlyList<AddressDto> ReplyTo,
    DateTimeOffset? Date,
    bool Seen,
    bool Flagged,
    bool Answered,
    bool Draft,
    IReadOnlyList<string> Labels,
    string BodyFormat,
    string Body,
    int BlockedExternalResources,
    bool Truncated,
    bool CanShowFull,
    bool CanShowImages,
    int ImagesShown,
    bool HasExternalImages,
    bool ImagesTrusted,
    SenderDto Sender,
    IReadOnlyList<AttachmentDto> Attachments,
    bool ReceiptRequested,
    UnsubscribeDto? Unsubscribe = null,
    Vinette.Api.Calendar.InvitationDto? Invitation = null,
    string? Pgp = null,
    SmimeCheckDto? Signature = null);

/// <summary>The outcome of the sender check.</summary>
/// <param name="Verdict"><c>verified</c>: the domain in the From line passed our server's checks; <c>suspicious</c>: the checks failed (show a warning); <c>unknown</c>: nothing reliable to say (show nothing).</param>
/// <param name="Domain">The domain of the From address the verdict is about; absent if the mail has none.</param>
public sealed record SenderDto(string Verdict, string? Domain);

/// <summary>A change of the marks of a message; only the members that are present change.</summary>
/// <param name="Seen">Read (true) or unread (false).</param>
/// <param name="Flagged">Marked with a flag (true) or not (false).</param>
public sealed record MessageFlagsPatch(bool? Seen, bool? Flagged);

/// <summary>The marks a message has.</summary>
/// <param name="Seen">Read.</param>
/// <param name="Flagged">Marked with a flag.</param>
/// <param name="Answered">Replied to.</param>
/// <param name="Draft">A draft.</param>
public sealed record MessageFlagsDto(bool Seen, bool Flagged, bool Answered, bool Draft);

public static partial class MessageEndpoints
{
    public static IEndpointRouteBuilder MapMessages(this IEndpointRouteBuilder api)
    {
        api.MapGet("/messages/{id}", GetAsync)
            .WithName("GetMessage")
            .WithTags("Mail")
            .Produces<MessageDetailDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPatch("/messages/{id}/flags", UpdateFlagsAsync)
            .WithName("UpdateMessageFlags")
            .WithTags("Mail")
            .Produces<MessageFlagsDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapGet("/messages/{id}/attachments/{partId}", DownloadAsync)
            .WithName("DownloadAttachment")
            .WithTags("Mail")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>Marks a message as read or unread and sets or removes its flag. Repeating a change is harmless.</summary>
    /// <param name="id">The message's identifier from the list.</param>
    private static async Task<IResult> UpdateFlagsAsync(
        MessageId id,
        MessageFlagsPatch? patch,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        CancellationToken cancellationToken)
    {
        var change = new MessageFlagChange(patch?.Seen, patch?.Flagged);
        if (change.IsEmpty)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "The body must say what to change: seen, flagged or both.",
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        var state = await gateway.ExecuteAsync(
            http.GetMailCredentials(sessions),
            (session, token) => session.UpdateFlagsAsync(id, change, token),
            cancellationToken);
        return Results.Ok(new MessageFlagsDto(state.Seen, state.Flagged, state.Answered, state.Draft));
    }

    /// <summary>
    /// An attached file, always as a download: <c>Content-Disposition: attachment</c> with the safe name, a type from a short
    /// list of harmless ones (anything else is plain bytes), <c>nosniff</c> so that the browser does not guess a more
    /// dangerous type, and a CSP that forbids everything in case the file is ever opened as a page. HTML and SVG are never
    /// shown from here.
    /// </summary>
    /// <param name="id">The message's identifier from the list.</param>
    /// <param name="partId">The attachment's <c>partId</c> from the message (<c>1.2.1</c>).</param>
    private static async Task<IResult> DownloadAsync(
        MessageId id,
        string partId,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        IMessageParser parser,
        CancellationToken cancellationToken)
    {
        if (!PartIdPattern().IsMatch(partId))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "partId is not a part address.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        var source = await gateway.ExecuteAsync(
            http.GetMailCredentials(sessions),
            (session, token) => session.GetMessageAsync(id, token),
            cancellationToken);

        using var stream = new MemoryStream(source.Content, writable: false);
        var attachment = await parser.ExtractAttachmentAsync(stream, partId, cancellationToken);
        if (attachment is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "There is no such attachment.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.NotFound });
        }

        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers["Referrer-Policy"] = "no-referrer";
        return Results.File(
            attachment.Content,
            AttachmentContentType.ForDownload(attachment.Attachment.ContentType),
            fileDownloadName: attachment.Attachment.FileName);
    }

    [GeneratedRegex(@"^[0-9]{1,4}(\.[0-9]{1,4}){0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex PartIdPattern();

    /// <param name="id">The message's identifier from the list (opaque text, use it as it is).</param>
    /// <param name="full">Show a very long body in full (up to a limit) instead of its beginning.</param>
    /// <param name="images">Load the pictures the body takes from the web (the application fetches them itself and embeds them). Off by default.</param>
    private static async Task<IResult> GetAsync(
        MessageId id,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        IMessageParser parser,
        IMessageHtmlSanitizer sanitizer,
        SenderVerifier senderVerifier,
        IExternalImageFetcher imageFetcher,
        IUnsubscribePoster unsubscribePoster,
        Vinette.Core.Calendar.ICalendarBook calendar,
        IUserSettingsStore settingsStore,
        IPgpPayloadReader pgpReader,
        ISignatureChecker signatureChecker,
        ClaimsPrincipal user,
        IOptions<ExternalImagesOptions> imageOptions,
        CancellationToken cancellationToken,
        [FromQuery] bool full = false,
        [FromQuery] bool images = false)
    {
        var credentials = http.GetMailCredentials(sessions);
        var source = await gateway.ExecuteAsync(
            credentials,
            (session, token) => session.GetMessageAsync(id, token),
            cancellationToken);

        using var stream = new MemoryStream(source.Content, writable: false);
        var parsed = await parser.ParseAsync(stream, cancellationToken);
        var sender = senderVerifier.Check(parsed.AuthenticationResults, parsed.From?.Address);
        var invitation = Vinette.Api.Calendar.InvitationEndpoints.Offer(
            await Vinette.Api.Calendar.InvitationEndpoints.FindAsync(parsed, source.Content, parser, cancellationToken),
            parsed,
            credentials.Address,
            sender,
            calendar.Enabled && credentials.Kind == MailAuthKind.Password && credentials.Route is null);

        var pgp = await pgpReader.FindAsync(source.Content, cancellationToken);
        var signature = await signatureChecker.CheckAsync(source.Content, parsed.From?.Address, cancellationToken);

        // A sender the reader trusts has the pictures loaded without asking, but only when the checks of the mail server
        // confirm that the mail really comes from them: the From line alone is easy to forge.
        var trusted = (await settingsStore.GetAsync(user.Identity!.Name!, cancellationToken)).TrustsImagesFrom(parsed.From?.Address);
        var showImages = images || (trusted && sender.Verdict == SenderVerdict.Verified);
        var result = await BodyOfAsync(parsed, sanitizer, full ? MessageLimits.FullBodyChars : MessageLimits.DefaultBodyChars, showImages, imageFetcher, imageOptions.Value.Enabled, cancellationToken);

        // What is in a mail is private: nothing in between may keep a copy.
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new MessageDetailDto(
            id.ToString(),
            parsed.Subject,
            parsed.From is null ? null : new AddressDto(parsed.From.Name, parsed.From.Address),
            [.. parsed.To.Select(a => new AddressDto(a.Name, a.Address))],
            [.. parsed.Cc.Select(a => new AddressDto(a.Name, a.Address))],
            [.. (parsed.ReplyTo ?? []).Select(a => new AddressDto(a.Name, a.Address))],
            parsed.Date,
            source.Seen,
            source.Flagged,
            source.Answered,
            source.Draft,
            source.Labels,
            result.Format,
            result.Body,
            result.Blocked,
            result.Truncated,
            result.Truncated && !full,
            result.CanShowImages > 0 && !showImages,
            result.ImagesShown,
            result.CanShowImages > 0,
            trusted,
            ToDto(sender),
            [.. parsed.Attachments.Select(a => new AttachmentDto(a.PartId, a.FileName, a.ContentType, a.Size, a.IsMessage))],
            ReceiptEndpoints.Requester(parsed, source) is not null,
            UnsubscribeEndpoints.Offer(parsed.Unsubscribe, unsubscribePoster.Enabled),
            invitation,
            pgp?.Kind,
            PgpEndpoints.ToDto(signature)));
    }

    private static SenderDto ToDto(SenderCheck check) => new(
        check.Verdict switch
        {
            SenderVerdict.Verified => "verified",
            SenderVerdict.Suspicious => "suspicious",
            _ => "unknown",
        },
        check.Domain);

    /// <summary>
    /// The HTML of the mail, cleaned; if it has none, is only blank after cleaning or is refused as hostile, the plain
    /// text made into HTML (and cleaned the same way, so that one rule covers everything that leaves the server).
    /// </summary>
    /// <summary>
    /// How many messages are cleaned at the same time: a slot is held until the cleaning has really ended, however long that takes, so that markup which
    /// keeps a worker busy cannot pile up workers (a request that gave up waiting leaves its worker running; it must not also leave the door open).
    /// </summary>
    internal static readonly int SanitizeSlotCount = Math.Max(2, Environment.ProcessorCount);

    private static readonly SemaphoreSlim SanitizeSlots = new(SanitizeSlotCount);

    /// <summary>
    /// Cleaning is bounded in length (the caller's limit), in time and in parallelism: markup that keeps the cleaner busy for longer than
    /// <see cref="MessageLimits.SanitizeTimeout"/> is given up on and treated as refused, and at most <see cref="SanitizeSlots"/> messages are cleaned at once
    /// (a request that finds no free slot for that long is answered with "busy", 503 with Retry-After, which the page retries).
    /// </summary>
    internal static async Task<SanitizedHtml> SanitizeWithinTimeAsync(IMessageHtmlSanitizer sanitizer, string html, Func<string, string?>? resolver, int limit, CancellationToken cancellationToken, Func<string, string?>? externalImage = null, TimeSpan? timeout = null, SemaphoreSlim? slots = null)
    {
        var wait = timeout ?? MessageLimits.SanitizeTimeout;
        slots ??= SanitizeSlots;
        if (!await slots.WaitAsync(wait, cancellationToken))
        {
            throw new MailBusyException("Too many messages are being prepared for reading.", wait);
        }

        Task<SanitizedHtml> work;
        try
        {
            work = Task.Run(
                () =>
                {
                    try
                    {
                        return sanitizer.Sanitize(html, resolver, limit, externalImage);
                    }
                    finally
                    {
                        _ = slots.Release();
                    }
                },
                CancellationToken.None);
        }
        catch
        {
            _ = slots.Release();
            throw;
        }

        try
        {
            return await work.WaitAsync(wait, cancellationToken);
        }
        catch (TimeoutException)
        {
            return new SanitizedHtml(string.Empty, 0, false, true);
        }
    }

    private sealed record BodyResult(string Format, string Body, int Blocked, bool Truncated, int CanShowImages, int ImagesShown);

    private static async Task<BodyResult> BodyOfAsync(
        ParsedMessage parsed,
        IMessageHtmlSanitizer sanitizer,
        int limit,
        bool showImages,
        IExternalImageFetcher fetcher,
        bool imagesEnabled,
        CancellationToken cancellationToken)
    {
        if (parsed.Html is not null)
        {
            var inline = new InlineImageResolver(parsed.InlineParts).Resolve;
            var clean = await SanitizeWithinTimeAsync(sanitizer, parsed.Html, inline, limit, cancellationToken);
            var asked = imagesEnabled ? clean.ExternalImageList.Count : 0;
            var shown = 0;
            if (showImages && imagesEnabled && asked > 0 && !clean.Rejected)
            {
                // The application fetches the pictures itself (the sender learns nothing about the reader) and puts them
                // into the body as data; what could not be fetched stays blocked.
                var fetched = await fetcher.FetchAsync(clean.ExternalImageList, cancellationToken);
                clean = await SanitizeWithinTimeAsync(sanitizer, parsed.Html, inline, limit, cancellationToken, fetched.GetValueOrDefault);
                shown = fetched.Count;
            }

            if (!clean.Rejected && (!string.IsNullOrWhiteSpace(clean.Html) || parsed.Text is null))
            {
                return string.IsNullOrWhiteSpace(clean.Html)
                    ? new BodyResult("empty", string.Empty, clean.BlockedExternalResources, clean.Truncated, 0, 0)
                    : new BodyResult("html", clean.Html, clean.BlockedExternalResources, clean.Truncated, asked, shown);
            }
        }

        if (!string.IsNullOrWhiteSpace(parsed.Text))
        {
            var linked = PlainTextHtml.ToHtml(parsed.Text, out var cut, limit);
            var clean = await SanitizeWithinTimeAsync(sanitizer, linked, null, IMessageHtmlSanitizer.MaxInputLength, cancellationToken);
            return new BodyResult("text", clean.Html, clean.BlockedExternalResources, cut || clean.Truncated, 0, 0);
        }

        return new BodyResult("empty", string.Empty, 0, false, 0, 0);
    }
}
