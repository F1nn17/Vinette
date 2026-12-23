using System.Text;
using Vinette.Api.Audit;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;

namespace Vinette.Api.Calendar;

/// <summary>A person invited to a meeting.</summary>
/// <param name="Name">The name; empty if the invitation names none.</param>
/// <param name="Address">The address; empty if the invitation names none.</param>
/// <param name="Response"><c>none</c> (no answer yet), <c>accepted</c>, <c>declined</c> or <c>tentative</c>.</param>
public sealed record InvitationAttendeeDto(string Name, string Address, string Response);

/// <summary>A meeting that a message speaks of (an <c>iCalendar</c> part, <c>text/calendar</c>).</summary>
/// <param name="Method"><c>request</c>: an invitation or a change of one; <c>cancel</c>: the meeting is called off; <c>publish</c>: an event shared as it is, no answer wanted (also a calendar file with no method); <c>reply</c>: somebody's answer to an invitation of the reader.</param>
/// <param name="Title">The title.</param>
/// <param name="Location">The place.</param>
/// <param name="Description">The description (cut at 2000 characters).</param>
/// <param name="Start">The start of the first time: a date for an all-day event, otherwise a time with an offset (UTC); the client shows it in the reader's time zone.</param>
/// <param name="End">The end, in the same form; for an all-day event the date after the last day.</param>
/// <param name="AllDay">A whole-day event.</param>
/// <param name="Repeat"><c>none</c>, <c>daily</c>, <c>weekly</c>, <c>monthly</c>, <c>yearly</c> or <c>custom</c>.</param>
/// <param name="Organizer">The organizer; absent if the invitation names none.</param>
/// <param name="AttendeeCount">How many are invited, in all.</param>
/// <param name="Attendees">The first ones of them (at most 10; for a <c>reply</c>, the one who answered).</param>
/// <param name="MyResponse">The answer of the reader as the invitation shows it: <c>none</c>, <c>accepted</c>, <c>declined</c> or <c>tentative</c>.</param>
/// <param name="Updated">The organizer has changed the meeting since it was first sent (its version number is above zero).</param>
/// <param name="CanRespond">The reader can answer it here (<c>POST /messages/{id}/invitation</c> with <c>accepted</c>, <c>declined</c> or <c>tentative</c>): an invitation with an organizer to answer to, from a sender the checks of the server do not call suspicious. For a <c>reply</c>: the answer of a guest can be taken into the meeting (<c>apply</c>).</param>
/// <param name="CanUseCalendar">The calendar is set up, so that the meeting can be put into it or taken out of it.</param>
/// <param name="OrganizerDiffers">The organizer's address is not the sender's: the answer goes to the organizer, and the reader is shown that.</param>
public sealed record InvitationDto(
    string Method,
    string Title,
    string Location,
    string Description,
    string Start,
    string End,
    bool AllDay,
    string Repeat,
    AddressDto? Organizer,
    int AttendeeCount,
    IReadOnlyList<InvitationAttendeeDto> Attendees,
    string MyResponse,
    bool Updated,
    bool CanRespond,
    bool CanUseCalendar,
    bool OrganizerDiffers);

/// <summary>What the reader decided about the meeting.</summary>
/// <param name="Response"><c>accepted</c>, <c>declined</c>, <c>tentative</c> (answer the organizer; accepted and tentative put the meeting into the calendar, declined takes it out), <c>add</c> (put a shared event into the calendar, no answer), <c>remove</c> (take a called-off meeting out of the calendar) or <c>apply</c> (take the answer of an invited person, which this message brings, into the meeting the reader organizes).</param>
public sealed record InvitationBody(string? Response);

/// <summary>What was done.</summary>
/// <param name="Response">What was asked.</param>
/// <param name="ReplySent">The answer went to the organizer.</param>
/// <param name="Calendar"><c>saved</c> (the meeting is in the calendar), <c>removed</c> (it is out), <c>updated</c> (the answer of a guest is in the meeting), <c>none</c> (the calendar is not set up here) or <c>failed</c> (the calendar server could not be reached; the answer, if one was asked for, was sent all the same).</param>
/// <param name="Copy">For a sent answer: what became of the copy in the "Sent" folder.</param>
public sealed record InvitationResultDto(string Response, bool ReplySent, string Calendar, string? Copy = null);

/// <summary>
/// Meetings in mail (VIN-224): a message with an <c>iCalendar</c> part shows a card (<see cref="InvitationDto"/> in <c>GET /messages/{id}</c>), and
/// <c>POST /messages/{id}/invitation</c> answers it. Everything is read from the message on the server, never from the request. The part is only read, never run:
/// no alarms, no attachments, no links are followed. The answer goes to the organizer named in the invitation (and to nobody else), counts against the sending limits
/// and is kept in "Sent" like any mail the reader sends.
/// </summary>
public static class InvitationEndpoints
{
    /// <summary>The largest <c>.ics</c> part read, in bytes.</summary>
    public const int MaxBytes = 256 * 1024;

    public static IEndpointRouteBuilder MapInvitations(this IEndpointRouteBuilder api)
    {
        api.MapPost("/messages/{id}/invitation", RespondAsync)
            .WithName("RespondToInvitation")
            .WithTags("Mail")
            .Produces<InvitationResultDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>The meeting the message speaks of: the first calendar part that holds an event of an iTIP kind; null if there is none.</summary>
    internal static async Task<(CalendarFile File, CalendarEvent Event)?> FindAsync(ParsedMessage parsed, byte[] source, IMessageParser parser, CancellationToken cancellationToken)
    {
        var part = parsed.Attachments.FirstOrDefault(a =>
            !a.IsMessage && a.Size is > 0 and <= MaxBytes
            && (a.ContentType is "text/calendar" or "application/ics" || a.FileName.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)));
        if (part is null)
        {
            return null;
        }

        using var stream = new MemoryStream(source, writable: false);
        var content = await parser.ExtractAttachmentAsync(stream, part.PartId, cancellationToken);
        if (content is null || content.Content.Length > MaxBytes)
        {
            return null;
        }

        if (ICalCodec.Parse(Encoding.UTF8.GetString(content.Content)) is not { } file)
        {
            return null;
        }

        if (file.Method is not (null or "REQUEST" or "CANCEL" or "PUBLISH" or "REPLY"))
        {
            return null;
        }

        var main = file.Events.FirstOrDefault(e => e.RecurrenceId is null) ?? file.Events[0];
        return (file, main);
    }

    private static string KindOf(string? method) => method switch
    {
        "REQUEST" => "request",
        "CANCEL" => "cancel",
        "REPLY" => "reply",
        _ => "publish",
    };

    private static string ResponseOf(string? partStat) => partStat switch
    {
        "ACCEPTED" => "accepted",
        "DECLINED" => "declined",
        "TENTATIVE" => "tentative",
        _ => "none",
    };

    /// <summary>
    /// The answer an <c>iTIP</c> reply brings (VIN-266), if the reader may take it into the meeting they organize: the reply names the reader as organizer, has one attendee, who is the
    /// one who sent it (and whose message the checks of the server do not call suspicious), and an answer. Null otherwise.
    /// </summary>
    private static (string Address, string PartStat)? AnswerOf(CalendarEvent e, ParsedMessage parsed, string myAddress, SenderCheck sender) =>
        sender.Verdict != SenderVerdict.Suspicious
        && e.Organizer is { } organizer && organizer.Address.Equals(myAddress, StringComparison.OrdinalIgnoreCase)
        && e.Attendees is [{ Address.Length: > 0 } who]
        && who.Address.Equals(parsed.From?.Address, StringComparison.OrdinalIgnoreCase)
        && who.PartStat is "ACCEPTED" or "DECLINED" or "TENTATIVE"
            ? (who.Address, who.PartStat)
            : null;

    private static bool Differs(CalendarEvent e, ParsedMessage parsed) =>
        e.Organizer is { Address.Length: > 0 } organizer && !string.Equals(organizer.Address, parsed.From?.Address, StringComparison.OrdinalIgnoreCase);

    /// <summary>What to show for a message that holds a meeting; null for other mail.</summary>
    internal static InvitationDto? Offer((CalendarFile File, CalendarEvent Event)? found, ParsedMessage parsed, string myAddress, SenderCheck sender, bool calendarAvailable)
    {
        if (found is not { } meeting)
        {
            return null;
        }

        var e = meeting.Event;
        var method = KindOf(meeting.File.Method);
        var mine = e.Attendees.FirstOrDefault(a => a.Address.Equals(myAddress, StringComparison.OrdinalIgnoreCase));
        var repeat = e.RuleText is null ? "none" : e.Recurrence is { Interval: 1, Count: null, Until: null, ByDay.Count: 0, ByMonthDay.Count: 0, ByMonth.Count: 0 } rule ? rule.Frequency.ToLowerInvariant() : "custom";
        var description = e.Description.Length > 2000 ? e.Description[..2000] : e.Description;
        return new InvitationDto(
            method,
            e.Summary,
            e.Location,
            description,
            CalendarEndpoints.Wire(e.Start, e.AllDay),
            CalendarEndpoints.Wire(e.End, e.AllDay),
            e.AllDay,
            repeat,
            e.Organizer is { } o ? new AddressDto(o.Name, o.Address) : null,
            e.Attendees.Count,
            [.. e.Attendees.Take(10).Select(a => new InvitationAttendeeDto(a.Name, a.Address, ResponseOf(a.PartStat)))],
            mine is null ? "none" : ResponseOf(mine.PartStat),
            e.Sequence > 0,
            (method == "request" && e.Organizer is { Address.Length: > 0 } && sender.Verdict != SenderVerdict.Suspicious) || (method == "reply" && calendarAvailable && AnswerOf(e, parsed, myAddress, sender) is not null),
            calendarAvailable,
            Differs(e, parsed));
    }

    private static async Task<IResult> RespondAsync(
        MessageId id,
        InvitationBody? body,
        HttpContext http,
        SessionService sessions,
        IMailGateway gateway,
        IMessageParser parser,
        IMessageComposer composer,
        IOutgoingMail outgoing,
        ISendLimiter limiter,
        ICalendarBook calendar,
        SenderVerifier senderVerifier,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var response = body?.Response;
        if (response is not ("accepted" or "declined" or "tentative" or "add" or "remove" or "apply"))
        {
            return Problem(StatusCodes.Status400BadRequest, "response must be accepted, declined, tentative, add, remove or apply.", ErrorCodes.BadRequest);
        }

        var credentials = http.GetMailCredentials(sessions);
        var source = await gateway.ExecuteAsync(credentials, (session, token) => session.GetMessageAsync(id, token), cancellationToken);
        ParsedMessage parsed;
        using (var stream = new MemoryStream(source.Content, writable: false))
        {
            parsed = await parser.ParseAsync(stream, cancellationToken);
        }

        if (await FindAsync(parsed, source.Content, parser, cancellationToken) is not { } found)
        {
            return Problem(StatusCodes.Status400BadRequest, "This message holds no meeting.", ErrorCodes.NoInvitation);
        }

        var e = found.Event;
        var method = KindOf(found.File.Method);
        var ip = http.Connection.RemoteIpAddress?.ToString();
        var withCalendar = calendar.Enabled && credentials.Kind == MailAuthKind.Password;

        InvitationStep step;
        switch (response)
        {
            case "add" when method == "publish" || method == "request":
                step = withCalendar
                    ? new(Calendar: CalendarOutcome(await calendar.SaveInvitationAsync(credentials, e, credentials.Address, "NEEDS-ACTION", cancellationToken)))
                    : NoCalendar();
                break;

            case "apply" when method == "reply" && AnswerOf(e, parsed, credentials.Address, senderVerifier.Check(parsed.AuthenticationResults, parsed.From?.Address)) is { } answer:
                step = withCalendar
                    ? new(Calendar: await calendar.ApplyReplyAsync(credentials, e.Uid, answer.Address, answer.PartStat, cancellationToken) ? "updated" : "none")
                    : NoCalendar();
                break;

            case "remove" when method == "cancel":
                step = withCalendar
                    ? new(Calendar: await calendar.RemoveByUidAsync(credentials, e.Uid, cancellationToken) ? "removed" : "failed")
                    : NoCalendar();
                break;

            case "accepted" or "declined" or "tentative" when method == "request" && e.Organizer is { Address.Length: > 0 } organizer
                && senderVerifier.Check(parsed.AuthenticationResults, parsed.From?.Address).Verdict != SenderVerdict.Suspicious:
                step = await AnswerInvitationAsync(response, e, organizer, credentials, withCalendar, http, limiter, composer, outgoing, calendar, cancellationToken);
                break;

            default:
                return Problem(StatusCodes.Status400BadRequest, "This answer does not fit this message.", ErrorCodes.NoInvitation);
        }

        if (step.Refusal is not null)
        {
            if (step.RefusedByServer)
            {
                Record(audit, credentials, ip, response, "failed", replySent: false, "none");
            }

            return step.Refusal;
        }

        Record(audit, credentials, ip, response, "succeeded", step.ReplySent, step.Calendar);
        return Results.Ok(new InvitationResultDto(response, step.ReplySent, step.Calendar, step.Copy));
    }

    /// <summary>What an answer to an invitation did, or why it is refused.</summary>
    private sealed record InvitationStep(IResult? Refusal = null, bool RefusedByServer = false, bool ReplySent = false, string Calendar = "none", string? Copy = null);

    private static InvitationStep NoCalendar() =>
        new(Problem(StatusCodes.Status404NotFound, "The calendar is not available here.", ErrorCodes.CalendarDisabled));

    /// <summary>Accepts, declines or answers "maybe": the answer is sent, and then the meeting is put into the calendar or taken out of it.</summary>
    private static async Task<InvitationStep> AnswerInvitationAsync(
        string response,
        CalendarEvent e,
        CalendarPerson organizer,
        MailCredentials credentials,
        bool withCalendar,
        HttpContext http,
        ISendLimiter limiter,
        IMessageComposer composer,
        IOutgoingMail outgoing,
        ICalendarBook calendar,
        CancellationToken cancellationToken)
    {
        // The answer goes out in the reader's name, so it counts against the same limits as a mail the reader writes.
        if (await limiter.TryAcquireAsync(credentials.Key, 1, cancellationToken) is { } wait)
        {
            return new(SendRateLimiter.Refusal(wait, http));
        }

        var step = await SendAnswerAsync(response, e, organizer, credentials, composer, outgoing, cancellationToken);
        if (step.Refusal is not null || !withCalendar)
        {
            return step;
        }

        return step with
        {
            Calendar = response == "declined"
                ? await calendar.RemoveByUidAsync(credentials, e.Uid, cancellationToken) ? "removed" : "failed"
                : CalendarOutcome(await calendar.SaveInvitationAsync(credentials, e, credentials.Address, response.ToUpperInvariant(), cancellationToken)),
        };
    }

    /// <summary>Writes the answer and sends it to the organizer alone.</summary>
    private static async Task<InvitationStep> SendAnswerAsync(
        string response,
        CalendarEvent e,
        CalendarPerson organizer,
        MailCredentials credentials,
        IMessageComposer composer,
        IOutgoingMail outgoing,
        CancellationToken cancellationToken)
    {
        try
        {
            var calendarText = ICalCodec.WriteReply(e, credentials.Address, string.Empty, response.ToUpperInvariant());
            var mail = composer.ComposeInvitationReply(new InvitationReply(
                new MailAddressInfo(string.Empty, credentials.Address),
                new MailAddressInfo(organizer.Name, organizer.Address),
                SubjectFor(response, e.Summary),
                $"{credentials.Address} {TextFor(response)}: {e.Summary}",
                calendarText));
            var outcome = await outgoing.SendComposedAsync(credentials, mail, cancellationToken);
            return new(ReplySent: true, Copy: SendEndpoints.CopyName(outcome.Copy));
        }
        catch (ArgumentException)
        {
            return new(Problem(StatusCodes.Status400BadRequest, "The organizer's address is not an address.", ErrorCodes.BadRequest));
        }
        catch (MailRejectedException)
        {
            return new(Problem(StatusCodes.Status422UnprocessableEntity, "The mail server refused the mail.", ErrorCodes.SendRefused), RefusedByServer: true);
        }
        catch (MailUnavailableException unavailable) when (unavailable.MessageMayHaveBeenSent)
        {
            return new(Problem(StatusCodes.Status503ServiceUnavailable, "The connection broke while the mail was being handed over; it may have been sent.", ErrorCodes.SendUncertain));
        }
    }

    private static string CalendarOutcome(InvitationSaved saved) => saved switch
    {
        InvitationSaved.Saved => "saved",
        InvitationSaved.NoCalendar => "none",
        _ => "failed",
    };

    private static string SubjectFor(string response, string title) =>
        (response switch { "accepted" => "Accepted: ", "declined" => "Declined: ", _ => "Tentative: " }) + title;

    private static string TextFor(string response) =>
        response switch { "accepted" => "has accepted the invitation", "declined" => "has declined the invitation", _ => "has tentatively accepted the invitation" };

    private static void Record(IAuditLog audit, MailCredentials credentials, string? ip, string response, string outcome, bool replySent, string calendar) =>
        audit.Record(new AuditEvent("message.invitation", outcome, credentials.Address, ip, new Dictionary<string, string>
        {
            ["response"] = response,
            ["reply"] = replySent ? "true" : "false",
            ["calendar"] = calendar,
        }));

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
