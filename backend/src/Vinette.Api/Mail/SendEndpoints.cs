using Vinette.Api.Errors;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Attachments;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>A message to send.</summary>
/// <param name="FromName">The name to show with the sender's address (the sender itself is always the signed-in mailbox).</param>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Bcc">The hidden recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Text">The plain text.</param>
/// <param name="Html">The HTML body, if the message is formatted.</param>
/// <param name="AttachmentIds">The ids of uploaded files (<c>POST /attachments</c>) to attach.</param>
/// <param name="InReplyTo">The Message-ID of the message this is a reply to.</param>
/// <param name="References">The Message-IDs of the conversation so far.</param>
/// <param name="DraftId">The draft this message was written from (its last <c>id</c> from <c>POST /drafts</c>): deleted once the message is out.</param>
/// <param name="RequestReceipt">Ask the recipients for a read receipt (a Disposition-Notification-To header naming the sender). Off by default.</param>
/// <param name="FromAddress">The address to send from: the mailbox itself (the default) or one of the addresses saved in the settings (<c>identities</c>); anything else is 400 <c>identity_not_allowed</c>.</param>
/// <param name="PgpMime">An encrypted or signed body made in the browser (VIN-264, ADR-0027): a whole <c>multipart/encrypted</c> or <c>multipart/signed</c> entity (RFC 3156, seven-bit, CRLF). It goes into the mail as it is; the text, the HTML and the files of the request must then be empty. 400 if it is not such an entity.</param>
public sealed record SendRequest(
    string? FromName,
    IReadOnlyList<AddressDto>? To,
    IReadOnlyList<AddressDto>? Cc,
    IReadOnlyList<AddressDto>? Bcc,
    string? Subject,
    string? Text,
    string? Html,
    IReadOnlyList<string>? AttachmentIds,
    string? InReplyTo,
    IReadOnlyList<string>? References,
    string? DraftId,
    bool RequestReceipt = false,
    string? FromAddress = null,
    string? PgpMime = null);

/// <summary>A message that went out.</summary>
/// <param name="MessageId">The Message-ID of the message that was sent.</param>
/// <param name="Copy">What became of the copy in the "Sent" folder: <c>saved</c>, <c>no_sent_folder</c> (the mailbox has none) or <c>failed</c>.</param>
/// <param name="CopyId">The id of the copy in the "Sent" folder, if it is known.</param>
/// <param name="DraftRemoved">False if the draft it was written from could not be deleted (it stays in the drafts folder).</param>
public sealed record SentDto(string MessageId, string Copy, string? CopyId, bool DraftRemoved);

/// <summary>
/// Sending (VIN-138): <c>POST /messages</c> sends a message from the signed-in mailbox, keeps a copy in "Sent", and tidies up: the uploaded
/// files it used and the draft it was written from are removed, and the recipients are remembered for suggestions. Once the message is out
/// nothing that follows can fail the answer, and a failed send is never repeated by the server.
/// </summary>
public static partial class SendEndpoints
{
    /// <summary>How long the tidying after a send may take; it is not tied to the request, which may be gone by then.</summary>
    private static readonly TimeSpan TidyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The biggest request to send or put off a message: an encrypted body with its files in it (VIN-264) is the files made base64 twice over.</summary>
    internal const long MaxSendBodyBytes = 64L * 1024 * 1024;

    public static IEndpointRouteBuilder MapSend(this IEndpointRouteBuilder api)
    {
        api.MapPost("/messages", SendAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxSendBodyBytes))
            .WithName("SendMessage")
            .WithTags("Send")
            .Produces<SentDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>The address to send from (VIN-209): the mailbox, or a saved address on an allowed domain; null if the user may not send from the one asked for.</summary>
    internal static async Task<string?> ResolveFromAsync(string? requested, MailCredentials credentials, Vinette.Core.Settings.IUserSettingsStore settings, Vinette.Api.Configuration.IdentityOptions options, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requested) && Vinette.Api.Settings.SenderIdentity.IsAddress(credentials.Address))
        {
            return credentials.Address;
        }

        return Vinette.Api.Settings.SenderIdentity.Resolve(requested, credentials.Address, await settings.GetAsync(credentials.Key, cancellationToken), credentials.Route is null ? options : options.WithoutDelegations());
    }

    /// <summary>VIN-228: a send as a shared address says in the audit log whose identity it used (the address is one the administrator configured, not a recipient).</summary>
    internal static Dictionary<string, string> WithDelegation(this Dictionary<string, string> details, string from, string mailbox, Vinette.Api.Configuration.IdentityOptions options)
    {
        if (Vinette.Api.Settings.SenderIdentity.DelegatedAddress(from, mailbox, options) is { } delegated)
        {
            details["onBehalfOf"] = delegated;
        }

        return details;
    }

    /// <summary>VIN-257: adds the shared address a send was made as (null: the mailbox's own address, nothing to add).</summary>
    internal static Dictionary<string, string> WithOnBehalfOf(this Dictionary<string, string> details, string? delegated)
    {
        if (delegated is not null)
        {
            details["onBehalfOf"] = delegated;
        }

        return details;
    }

    internal static IResult NotAllowedSender() =>
        Problem(StatusCodes.Status400BadRequest, "You cannot send from this address: add it in the settings first.", ErrorCodes.IdentityNotAllowed);

    internal static MailAddressInfo ToInfo(AddressDto a) => new(a.Name ?? string.Empty, a.Address ?? string.Empty);

    internal static string CopyName(SentCopyOutcome outcome) => outcome switch
    {
        SentCopyOutcome.Saved => "saved",
        SentCopyOutcome.NoSentFolder => "no_sent_folder",
        _ => "failed",
    };

    /// <summary>
    /// 400 for what cannot be built or sent as asked (no recipient, a malformed address, too many recipients, a subject that is too long, an
    /// unknown file or draft id); 422 <c>recipient_rejected</c> (with the address) or <c>send_refused</c> when the mail server refuses the
    /// recipient, the sender or the message; 413 <c>send_too_large</c>; 503 <c>send_uncertain</c> when the connection broke after the message
    /// was handed over (it may have gone: look in "Sent" before sending again), and 503 <c>mail_unavailable</c> when it did not.
    /// </summary>
    private static async Task<IResult> SendAsync(
        SendRequest request,
        HttpContext http,
        SessionService sessions,
        IOutgoingMail outgoing,
        IDrafts drafts,
        IAttachmentStore store,
        IRecipientSuggestions suggestions,
        IMessageHtmlSanitizer sanitizer,
        ISendLimiter limiter,
        MailboxGate gate,
        Vinette.Api.Audit.IAuditLog audit,
        Vinette.Core.Settings.IUserSettingsStore settings,
        Microsoft.Extensions.Options.IOptions<Vinette.Api.Configuration.IdentityOptions> identities,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        MessageId? draft = null;
        if (!string.IsNullOrEmpty(request.DraftId))
        {
            if (!MessageId.TryParse(request.DraftId, out var parsed))
            {
                return Problem(StatusCodes.Status400BadRequest, "The draft is not a message id.", ErrorCodes.BadRequest);
            }

            draft = parsed;
        }

        var credentials = http.GetMailCredentials(sessions);
        var from = await ResolveFromAsync(request.FromAddress, credentials, settings, identities.Value, cancellationToken);
        if (from is null)
        {
            return NotAllowedSender();
        }

        // One send of a mailbox at a time, and the limit is asked BEFORE the uploaded files (up to 25 MB, copied again to build the MIME) are read into
        // memory: a hundred parallel requests with a stolen session, however they end, must not hold gigabytes.
        using var turn = await gate.EnterAsync(TurnKey(credentials.Key), cancellationToken);
        if (await limiter.CheckAsync(credentials.Key, RequestRecipients(request.To, request.Cc, request.Bcc), cancellationToken) is { } early)
        {
            LogSendLimited(loggers.CreateLogger("Vinette.Api.Mail.Send"), credentials.Address, (int)Math.Ceiling(early.TotalSeconds));
            return SendRateLimiter.Refusal(early, http);
        }

        var files = await OutgoingFiles.LoadAsync(store, credentials.Key, request.AttachmentIds, cancellationToken);
        if (files is null)
        {
            return Problem(StatusCodes.Status400BadRequest, "An attached file is not there (any more).", ErrorCodes.BadRequest);
        }

        if (OutgoingHtml.Clean(request.Html, sanitizer, out var html) is { } refused)
        {
            return refused;
        }

        var message = ToMessage(request, credentials, files, html, from);

        // What one mailbox may send is limited (a stolen session must not become a spammer); a send that is refused here is not counted.
        if (await limiter.TryAcquireAsync(credentials.Key, SendRecipients(message), cancellationToken) is { } wait)
        {
            LogSendLimited(loggers.CreateLogger("Vinette.Api.Mail.Send"), credentials.Address, (int)Math.Ceiling(wait.TotalSeconds));
            audit.Record(new Vinette.Api.Audit.AuditEvent("message.send", "limited", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return SendRateLimiter.Refusal(wait, http);
        }

        SendOutcome outcome;
        try
        {
            outcome = await outgoing.SendAsync(credentials, message, cancellationToken);
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The message needs a recipient, and an address that is not an address, too many recipients or too long a subject cannot be sent.", ErrorCodes.BadRequest);
        }
        catch (MailRejectedException rejected)
        {
            return Rejected(rejected);
        }
        catch (MailUnavailableException unavailable) when (unavailable.MessageMayHaveBeenSent)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "The connection broke while the message was being handed over; it may have been sent. Look in the sent messages before sending it again.", ErrorCodes.SendUncertain);
        }

        // The message is out: what follows must not fail the answer. Only counts are recorded, never the addresses or the subject.
        audit.Record(new Vinette.Api.Audit.AuditEvent("message.send", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["recipients"] = SendRecipients(message).ToString(System.Globalization.CultureInfo.InvariantCulture), ["attachments"] = files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) }.WithDelegation(from, credentials.Address, credentials.Route is null ? identities.Value : identities.Value.WithoutDelegations())));
        suggestions.Remember(credentials.Key, [.. message.To, .. message.Cc, .. message.Bcc]);
        var draftRemoved = await TidyAsync(request.AttachmentIds, draft, credentials, store, drafts, loggers);

        return Results.Ok(new SentDto(outcome.Message.MessageId, CopyName(outcome.Copy), outcome.CopyId?.ToString(), draftRemoved));
    }

    /// <summary>The message as the user wrote it, from the mailbox that is signed in.</summary>
    internal static OutgoingMessage ToMessage(SendRequest request, MailCredentials credentials, List<OutgoingAttachment> files, string? cleanHtml, string? fromAddress = null) =>
        new(
            new MailAddressInfo(request.FromName ?? string.Empty, fromAddress ?? credentials.Address),
            [.. (request.To ?? []).Select(ToInfo)],
            [.. (request.Cc ?? []).Select(ToInfo)],
            [.. (request.Bcc ?? []).Select(ToInfo)],
            request.Subject ?? string.Empty,
            request.Text,
            cleanHtml,
            files,
            request.InReplyTo,
            request.References,
            RequestReceipt: request.RequestReceipt,
            PgpMime: request.PgpMime);

    /// <summary>
    /// What follows once a message is out or is safe in the queue: the uploaded files it used are removed and the draft it was written from is
    /// deleted. Nothing here may fail the answer, and a client that has gone away must not stop it. False if the draft could not be deleted.
    /// </summary>
    internal static async Task<bool> TidyAsync(
        IReadOnlyList<string>? attachmentIds,
        MessageId? draft,
        MailCredentials credentials,
        IAttachmentStore store,
        IDrafts drafts,
        ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger("Vinette.Api.Mail.Send");
        using var timeout = new CancellationTokenSource(TidyTimeout);
        foreach (var id in (attachmentIds ?? []).Distinct(StringComparer.Ordinal))
        {
            try
            {
                _ = await store.RemoveAsync(credentials.Key, id, timeout.Token);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                FileNotRemoved(logger, exception.GetType().Name);
            }
        }

        if (draft is null)
        {
            return true;
        }

        try
        {
            _ = await drafts.DeleteAsync(credentials, draft.Value, timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is MailUnavailableException or MailBusyException or MailAccessRevokedException or OperationCanceledException)
        {
            DraftNotDeleted(logger, exception.GetType().Name);
            return false;
        }
    }

    private static IResult Rejected(MailRejectedException rejected) => rejected.Reason switch
    {
        SendRejection.Recipient => Results.Problem(
            statusCode: StatusCodes.Status422UnprocessableEntity,
            title: "The mail server does not accept a recipient.",
            extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.RecipientRejected, ["address"] = rejected.Address }),
        SendRejection.Sender => Problem(StatusCodes.Status422UnprocessableEntity, "The mail server does not let this mailbox send as that address.", ErrorCodes.SenderRejected),
        SendRejection.TooLarge => Problem(StatusCodes.Status413PayloadTooLarge, "The message is too large for the mail server.", ErrorCodes.SendTooLarge),
        _ => Problem(StatusCodes.Status422UnprocessableEntity, "The mail server refused the message.", ErrorCodes.SendRefused),
    };

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>The gate that lets one send, scheduling or draft save of a mailbox through at a time (not the one that guards the queue's size).</summary>
    internal static string TurnKey(string mailbox) => "send:" + mailbox;

    /// <summary>The number of different people a request names, before any of it is built.</summary>
    internal static int RequestRecipients(params IReadOnlyList<AddressDto>?[] lists) =>
        lists.SelectMany(list => list ?? []).Select(a => (a.Address ?? string.Empty).Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>The number of different people the message goes to, for the limit on recipients.</summary>
    internal static int SendRecipients(OutgoingMessage message) =>
        message.To.Concat(message.Cc).Concat(message.Bcc).Select(a => a.Address.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Address} reached the limit of sent messages: answered 429, try again in {RetryAfterSeconds} s")]
    private static partial void LogSendLimited(ILogger logger, string address, int retryAfterSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A file of a sent message could not be removed ({Reason}); it is removed when it expires")]
    private static partial void FileNotRemoved(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The draft of a sent message could not be deleted ({Reason})")]
    private static partial void DraftNotDeleted(ILogger logger, string reason);
}
