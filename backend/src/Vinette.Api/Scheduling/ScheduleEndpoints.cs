using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Attachments;
using Vinette.Core.Mail;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Scheduling;

/// <summary>A message to send later: the same members as a message to send now, and the time.</summary>
/// <param name="SendAt">When it goes (an instant, with its offset). At least <c>Scheduling:MinDelay</c> from now and at most <c>Scheduling:MaxDelay</c>.</param>
/// <param name="FromName">The name to show with the sender's address (the sender itself is always the signed-in mailbox).</param>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Bcc">The hidden recipients.</param>
/// <param name="Subject">The subject.</param>
/// <param name="Text">The plain text.</param>
/// <param name="Html">The HTML body, if the message is formatted.</param>
/// <param name="AttachmentIds">The ids of uploaded files to attach.</param>
/// <param name="InReplyTo">The Message-ID of the message this is a reply to.</param>
/// <param name="References">The Message-IDs of the conversation so far.</param>
/// <param name="DraftId">The draft this message was written from: deleted once the message is in the queue.</param>
/// <param name="RequestReceipt">Ask the recipients for a read receipt.</param>
/// <param name="FromAddress">The address to send from: the mailbox itself (the default) or one of the addresses saved in the settings (<c>identities</c>); anything else is 400 <c>identity_not_allowed</c>.</param>
/// <param name="PgpMime">An encrypted or signed body made in the browser (as for sending now); the text, the HTML and the files must then be empty.</param>
public sealed record ScheduleRequest(
    DateTimeOffset? SendAt,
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

/// <summary>A message that is sent later.</summary>
/// <param name="Id">The id, for cancelling it.</param>
/// <param name="SendAt">When it goes.</param>
/// <param name="Subject">The subject.</param>
/// <param name="To">The main recipients.</param>
/// <param name="Cc">The copy recipients (the hidden ones are not shown).</param>
/// <param name="State"><c>pending</c> (waits for its time) or <c>failed</c> (could not be sent).</param>
/// <param name="Problem">For a failed one: the code of what went wrong (a code of the API, such as <c>recipient_rejected</c> or <c>mail_unavailable</c>).</param>
/// <param name="InDrafts">For a failed one: it is among the drafts (otherwise it will be put there at the next sign-in).</param>
public sealed record ScheduledDto(string Id, DateTimeOffset SendAt, string Subject, IReadOnlyList<AddressDto> To, IReadOnlyList<AddressDto> Cc, string State, string? Problem, bool InDrafts);

/// <summary>A message was put in the queue.</summary>
/// <param name="Item">The scheduled message.</param>
/// <param name="DraftRemoved">False if the draft it was written from could not be deleted (it stays among the drafts).</param>
public sealed record ScheduleResponse(ScheduledDto Item, bool DraftRemoved);

/// <summary>The scheduled messages of the mailbox, soonest first.</summary>
/// <param name="Items">The messages.</param>
public sealed record ScheduledListResponse(IReadOnlyList<ScheduledDto> Items);

/// <summary>
/// Sending later (VIN-107, ADR-0008): <c>POST /scheduled</c> puts a message in the queue, <c>GET /scheduled</c> lists the queue,
/// <c>DELETE /scheduled/{id}</c> cancels a message (it goes back among the drafts).
/// </summary>
public static class ScheduleEndpoints
{
    public static IEndpointRouteBuilder MapScheduled(this IEndpointRouteBuilder api)
    {
        api.MapPost("/scheduled", ScheduleAsync)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(SendEndpoints.MaxSendBodyBytes))
            .WithName("ScheduleMessage")
            .WithTags("Scheduled")
            .Produces<ScheduleResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        api.MapGet("/scheduled", ListAsync)
            .WithName("ListScheduled")
            .WithTags("Scheduled")
            .Produces<ScheduledListResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapDelete("/scheduled/{id}", CancelAsync)
            .WithName("CancelScheduled")
            .WithTags("Scheduled")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static ScheduledDto ToDto(ScheduledMail m) => new(
        m.Id,
        m.SendAt,
        m.Subject,
        [.. m.To.Select(a => new AddressDto(a.Name, a.Address))],
        [.. m.Cc.Select(a => new AddressDto(a.Name, a.Address))],
        m.State == ScheduledState.Failed ? "failed" : "pending", // a message being sent or cancelled still counts as waiting
        m.Problem,
        m.InDrafts);

    /// <summary>
    /// Puts a message in the queue. 400 for a time that is missing, too soon (<c>schedule_too_soon</c>) or too far ahead (<c>schedule_too_late</c>), and for what
    /// cannot be built (no recipient, an address that is not one, an unknown file or draft); 409 <c>too_many_scheduled</c> when the mailbox has too many.
    /// </summary>
    private static async Task<IResult> ScheduleAsync(
        ScheduleRequest request,
        HttpContext http,
        SessionService sessions,
        ScheduledMailService scheduled,
        IDrafts drafts,
        IAttachmentStore store,
        IMessageHtmlSanitizer sanitizer,
        ISendLimiter limiter,
        MailboxGate gate,
        Vinette.Api.Audit.IAuditLog audit,
        Vinette.Core.Settings.IUserSettingsStore settings,
        Microsoft.Extensions.Options.IOptions<Vinette.Api.Configuration.IdentityOptions> identities,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (request.SendAt is not { } sendAt)
        {
            return Problem(StatusCodes.Status400BadRequest, "When to send the message is missing.", ErrorCodes.BadRequest);
        }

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
        if (credentials.Route is not null)
        {
            // The queue keeps the mailbox's credentials to send later; for an extra account they live in the session only, so nothing is put off for one (ADR-0028).
            return Problem(StatusCodes.Status400BadRequest, "Sending later is only for the mailbox you signed in with.", ErrorCodes.NotForThisMailbox);
        }

        var from = await SendEndpoints.ResolveFromAsync(request.FromAddress, credentials, settings, identities.Value, cancellationToken);
        if (from is null)
        {
            return SendEndpoints.NotAllowedSender();
        }

        // VIN-257: a message put off as a shared address says so in the audit log, when it is put off and when it goes (the address is one the administrator configured).
        var delegated = Vinette.Api.Settings.SenderIdentity.DelegatedAddress(from, credentials.Address, identities.Value);

        // The same order as when sending now: one at a time per mailbox, the limit before the files are read.
        using var turn = await gate.EnterAsync(SendEndpoints.TurnKey(credentials.Key), cancellationToken);
        if (await limiter.CheckAsync(credentials.Address, SendEndpoints.RequestRecipients(request.To, request.Cc, request.Bcc), cancellationToken) is { } early)
        {
            return SendRateLimiter.Refusal(early, http);
        }

        var files = await OutgoingFiles.LoadAsync(store, credentials.Address, request.AttachmentIds, cancellationToken);
        if (files is null)
        {
            return Problem(StatusCodes.Status400BadRequest, "An attached file is not there (any more).", ErrorCodes.BadRequest);
        }

        if (OutgoingHtml.Clean(request.Html, sanitizer, out var html) is { } badHtml)
        {
            return badHtml;
        }

        var message = SendEndpoints.ToMessage(
            new SendRequest(request.FromName, request.To, request.Cc, request.Bcc, request.Subject, request.Text, request.Html, request.AttachmentIds, request.InReplyTo, request.References, request.DraftId, request.RequestReceipt, from, request.PgpMime),
            credentials,
            files,
            html,
            from);

        // A message put off counts when it is put off (the user is told at once), not when its time comes: the same limits as for sending now.
        if (await limiter.TryAcquireAsync(credentials.Address, SendEndpoints.SendRecipients(message), cancellationToken) is { } wait)
        {
            return SendRateLimiter.Refusal(wait, http);
        }

        ScheduledMail item;
        try
        {
            item = await scheduled.ScheduleAsync(credentials, message, sendAt, cancellationToken, delegated);
        }
        catch (ScheduleRefusedException refused)
        {
            return refused.Reason switch
            {
                ScheduleRefusal.TooSoon => Problem(StatusCodes.Status400BadRequest, "The time is too soon: pick a later one.", ErrorCodes.ScheduleTooSoon),
                ScheduleRefusal.TooLate => Problem(StatusCodes.Status400BadRequest, "The time is too far ahead.", ErrorCodes.ScheduleTooLate),
                _ => Problem(StatusCodes.Status409Conflict, "There are too many scheduled messages.", ErrorCodes.TooManyScheduled),
            };
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The message needs a recipient, and an address that is not an address, too many recipients or too long a subject cannot be sent.", ErrorCodes.BadRequest);
        }

        // The message is safe in the queue: what follows must not fail the answer.
        audit.Record(new Vinette.Api.Audit.AuditEvent("message.schedule", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["id"] = item.Id, ["sendAt"] = item.SendAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["recipients"] = SendEndpoints.SendRecipients(message).ToString(System.Globalization.CultureInfo.InvariantCulture) }.WithOnBehalfOf(delegated)));
        var draftRemoved = await SendEndpoints.TidyAsync(request.AttachmentIds, draft, credentials, store, drafts, loggers);
        return Results.Created($"/api/v1/scheduled/{item.Id}", new ScheduleResponse(ToDto(item), draftRemoved));
    }

    /// <summary>The scheduled messages, soonest first. A failed one that still waits is put among the drafts by this call.</summary>
    private static async Task<IResult> ListAsync(HttpContext http, SessionService sessions, ScheduledMailService scheduled, CancellationToken cancellationToken)
    {
        var mailbox = http.GetMailCredentials(sessions);
        if (mailbox.Route is not null)
        {
            return Results.Ok(new ScheduledListResponse([])); // nothing is ever put off for an extra account
        }

        var items = await scheduled.ListAsync(mailbox, cancellationToken);
        return Results.Ok(new ScheduledListResponse([.. items.Select(ToDto)]));
    }

    /// <summary>Cancels a message: it goes back among the drafts and leaves the queue (a note of a failure is just removed). 404 if there is none; 409 <c>no_target_folder</c> without a drafts folder (it stays queued), 409 <c>scheduled_being_sent</c> while it is being handed to the mail server.</summary>
    private static async Task<IResult> CancelAsync(string id, HttpContext http, SessionService sessions, ScheduledMailService scheduled, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (credentials.Route is not null)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such scheduled message.", ErrorCodes.NotFound);
        }

        var outcome = await scheduled.CancelAsync(credentials, id, cancellationToken);
        if (outcome == CancelOutcome.Cancelled)
        {
            audit.Record(new Vinette.Api.Audit.AuditEvent("message.schedule_cancel", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["id"] = id }));
        }

        return Answer(outcome);
    }

    private static IResult Answer(CancelOutcome outcome) =>
        outcome switch
        {
            CancelOutcome.Cancelled => Results.NoContent(),
            CancelOutcome.NoDraftsFolder => Problem(StatusCodes.Status409Conflict, "The mailbox has no folder for drafts, so the message stays scheduled.", ErrorCodes.NoTargetFolder),
            CancelOutcome.BeingSent => Problem(StatusCodes.Status409Conflict, "The message is being sent this moment and cannot be taken back.", ErrorCodes.ScheduledBeingSent),
            _ => Problem(StatusCodes.Status404NotFound, "There is no such scheduled message.", ErrorCodes.NotFound),
        };

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
