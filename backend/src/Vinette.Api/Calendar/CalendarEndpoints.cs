using System.Globalization;
using Vinette.Api.Audit;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Sessions;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;

namespace Vinette.Api.Calendar;

/// <summary>One time of an event in the range asked for.</summary>
/// <param name="Id">The event this belongs to (how it is addressed in the API).</param>
/// <param name="ETag">The version of the event.</param>
/// <param name="Title">The title; empty if the event has none.</param>
/// <param name="Location">The place.</param>
/// <param name="Start">The start: a date (<c>2026-12-24</c>) for an all-day event, otherwise a time with an offset (UTC).</param>
/// <param name="End">The end, in the same form; for an all-day event the date after the last day.</param>
/// <param name="AllDay">A whole-day event.</param>
/// <param name="Repeating">This is one time of a series.</param>
/// <param name="Tentative">The event is marked as not certain.</param>
/// <param name="Occurrence">For a time of a series: the time of the series this one stands for (the same as <paramref name="Start"/> unless this occurrence was moved), in the form of <paramref name="Start"/>; it addresses the time in a change or a deletion of one occurrence. Absent for a single event.</param>
/// <param name="ReminderMinutes">How many minutes before the start the event's reminder fires; absent if it has none.</param>
public sealed record CalendarItemDto(string Id, string? ETag, string Title, string Location, string Start, string End, bool AllDay, bool Repeating, bool Tentative, string? Occurrence = null, int? ReminderMinutes = null);

/// <summary>The events of a range, earliest first.</summary>
/// <param name="Items">The times events happen.</param>
/// <param name="Truncated">There were more than the most that one answer holds; narrow the range.</param>
public sealed record CalendarRangeResponse(IReadOnlyList<CalendarItemDto> Items, bool Truncated);

/// <summary>An event, to read or to edit.</summary>
/// <param name="Id">How the event is addressed in the API.</param>
/// <param name="ETag">The version; send it back with a change or a deletion so that a change made meanwhile is not overwritten.</param>
/// <param name="Title">The title.</param>
/// <param name="Description">The description.</param>
/// <param name="Location">The place.</param>
/// <param name="Start">The start of the first time (form as in <see cref="CalendarItemDto"/>).</param>
/// <param name="End">The end of the first time.</param>
/// <param name="AllDay">A whole-day event.</param>
/// <param name="TimeZone">The time zone of the event if it was written in one (an IANA name); absent for UTC and for all-day events.</param>
/// <param name="Repeat"><c>none</c>, <c>daily</c>, <c>weekly</c>, <c>monthly</c>, <c>yearly</c>, or <c>custom</c> for a rule Vinette does not edit (it stays as it is when the event is changed).</param>
/// <param name="Organizer">Who organized the event, if it came as an invitation.</param>
/// <param name="Attendees">How many others were invited.</param>
/// <param name="ReminderMinutes">How many minutes before the start the reminder fires; absent if the event has none Vinette manages.</param>
/// <param name="ReminderCustom">The event has other alarms (e-mail, after the end, several): they stay as they are unless the reminder is changed, and even then only the plain one is touched.</param>
/// <param name="Occurrence">When the event was read at one time of a series: that time (see <see cref="CalendarItemDto.Occurrence"/>); the start and end are those of that time. Absent otherwise.</param>
public sealed record CalendarEventDto(string Id, string? ETag, string Title, string Description, string Location, string Start, string End, bool AllDay, string? TimeZone, string Repeat, string? Organizer, int Attendees, int? ReminderMinutes = null, bool ReminderCustom = false, string? Occurrence = null);

/// <summary>What a user writes for an event.</summary>
/// <param name="Title">The title (required).</param>
/// <param name="Description">The description.</param>
/// <param name="Location">The place.</param>
/// <param name="Start">The start: <c>2026-12-24</c> for an all-day event, otherwise a time with an offset.</param>
/// <param name="End">The end, in the same form; for an all-day event the date after the last day.</param>
/// <param name="AllDay">A whole-day event.</param>
/// <param name="TimeZone">The user's time zone (an IANA name); it keeps a series at the same hour through the change of summer time.</param>
/// <param name="Repeat"><c>none</c>, <c>daily</c>, <c>weekly</c>, <c>monthly</c>, <c>yearly</c>; or <c>custom</c> to leave the rule of the event as it is.</param>
/// <param name="ETag">For a change: the <c>etag</c> the event was read at; absent changes whatever version is there.</param>
/// <param name="ReminderMinutes">The reminder: absent leaves the alarms of the event as they are (a new event gets none), <c>-1</c> takes the plain reminder away, <c>0</c> to <c>40320</c> fires that many minutes before the start.</param>
/// <param name="Scope">For a change of an event that repeats: <c>all</c> (the default), <c>this</c> (only the occurrence named by <paramref name="Occurrence"/>) or <c>following</c> (that occurrence and the later ones; the answer is the new event they become).</param>
/// <param name="Occurrence">The time of the series that <paramref name="Scope"/> <c>this</c> or <c>following</c> starts at (<see cref="CalendarItemDto.Occurrence"/>).</param>
public sealed record CalendarEventBody(string? Title, string? Description, string? Location, string? Start, string? End, bool AllDay, string? TimeZone, string? Repeat, string? ETag = null, int? ReminderMinutes = null, string? Scope = null, string? Occurrence = null);

/// <summary>
/// The calendar (VIN-225, ADR-0026): <c>GET /calendar/events?from=&amp;to=</c> for a range, <c>POST /calendar/events</c>, <c>GET/PUT/DELETE /calendar/events/{id}</c>. The events live
/// on the administrator's CalDAV server; where it is not set up, or in the sign-in-through-the-organization mode, every call is 404 <c>calendar_disabled</c>. 503
/// <c>calendar_unavailable</c> when the server cannot be reached or does not take the mailbox's login; 409 <c>calendar_event_changed</c> when the event was changed
/// since the version a change started from. For an event that repeats, a change or a deletion may reach one occurrence only (<c>scope=this</c> with <c>occurrence</c>) or that one
/// and the later ones (<c>scope=following</c>), and <c>GET</c> with <c>occurrence</c> reads the event at one of its times (VIN-262).
/// </summary>
public static class CalendarEndpoints
{
    /// <summary>The longest range one call may ask for, in days (six weeks of a month view, with room to spare).</summary>
    public const int MaxRangeDays = 62;

    /// <summary>The most times one answer holds.</summary>
    public const int MaxItems = 2000;

    public static IEndpointRouteBuilder MapCalendar(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/calendar").WithTags("Calendar");
        group.MapGet("/events", RangeAsync).WithName("ListCalendarEvents").Produces<CalendarRangeResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPost("/events", CreateAsync).WithName("CreateCalendarEvent").Produces<CalendarEventDto>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapGet("/events/{id}", GetAsync).WithName("GetCalendarEvent").Produces<CalendarEventDto>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPut("/events/{id}", UpdateAsync).WithName("UpdateCalendarEvent").Produces<CalendarEventDto>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapDelete("/events/{id}", DeleteAsync).WithName("DeleteCalendarEvent").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    // ----- how times travel -----

    /// <summary>The wire form of a time: a date for an all-day event, a UTC time otherwise.</summary>
    internal static string Wire(DateTimeOffset time, bool allDay) =>
        allDay ? time.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static DateTimeOffset? ReadWire(string? text, bool allDay)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return allDay
            ? DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? new DateTimeOffset(day, TimeSpan.Zero) : null
            : DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) && HasOffset(text.Trim()) ? time.ToUniversalTime() : null;
    }

    /// <summary>Whether a time says what offset it is in (<c>Z</c> or <c>+02:00</c>): a time without one would be read in the server's zone.</summary>
    private static bool HasOffset(string text) => text.Length > 10 && (text.EndsWith('Z') || (text.Length > 6 && text[^6] is '+' or '-' && text[^3] == ':'));

    private static string RepeatOf(CalendarEvent e) =>
        e.RuleText is null
            ? "none"
            : e.Recurrence is { Interval: 1, Count: null, Until: null, ByDay.Count: 0, ByMonthDay.Count: 0, ByMonth.Count: 0 } rule
                ? rule.Frequency.ToLowerInvariant()
                : "custom";

    internal static CalendarEventDto ToDto(StoredEvent stored)
    {
        var e = stored.Master;
        return new CalendarEventDto(stored.Id, stored.ETag, e.Summary, e.Description, e.Location, Wire(e.Start, e.AllDay), Wire(e.End, e.AllDay), e.AllDay, e.TimeZone, RepeatOf(e), e.Organizer is { } o ? (o.Name.Length > 0 ? o.Name : o.Address) : null, e.Attendees.Count, e.ReminderMinutes, e.OtherAlarms, e.RecurrenceId is { } rid ? Wire(rid, e.AllDay) : null);
    }

    private static CalendarItemDto ToItem(CalendarEntry entry)
    {
        var e = entry.Occurrence.Event;
        var o = entry.Occurrence;
        return new CalendarItemDto(entry.Id, entry.ETag, e.Summary, e.Location, Wire(o.Start, e.AllDay), Wire(o.End, e.AllDay), e.AllDay, o.Repeating, e.Status == "TENTATIVE", o.Repeating ? Wire(e.RecurrenceId ?? o.Start, e.AllDay) : null, e.ReminderMinutes);
    }

    private static TimeZoneInfo ZoneOf(string? name) => ICalCodec.FindZone(name) ?? TimeZoneInfo.Utc;

    private static CalendarEventInput? ToInput(CalendarEventBody body, out string? problem)
    {
        var start = ReadWire(body.Start, body.AllDay);
        var end = ReadWire(body.End, body.AllDay);
        if (start is null || end is null)
        {
            problem = body.AllDay ? "start and end must be dates (yyyy-MM-dd)." : "start and end must be times with an offset (2026-12-24T10:00:00Z).";
            return null;
        }

        var repeat = string.IsNullOrEmpty(body.Repeat) ? "none" : body.Repeat == "custom" ? "keep" : body.Repeat;
        var input = new CalendarEventInput((body.Title ?? string.Empty).Trim(), body.Description ?? string.Empty, (body.Location ?? string.Empty).Trim(), start.Value, end.Value, body.AllDay, string.IsNullOrEmpty(body.TimeZone) ? null : body.TimeZone, repeat, body.ReminderMinutes);
        return input.IsValid(out problem) ? input : null;
    }

    /// <summary>A time of a series as it is sent: a date (<c>2026-12-24</c>) for a whole-day series, otherwise a time with an offset.</summary>
    private static DateTimeOffset? ReadOccurrence(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : ReadWire(text, allDay: text.Trim().Length == 10);

    /// <summary>The scope and the time of a change of one occurrence; null if they are not valid together (a scope other than all needs a time).</summary>
    private static bool TryScope(string? scope, string? occurrence, out OccurrenceScope result, out DateTimeOffset? at)
    {
        at = ReadOccurrence(occurrence);
        switch (scope?.Trim().ToLowerInvariant())
        {
            case null or "" or "all":
                result = OccurrenceScope.All;
                return true;
            case "this":
                result = OccurrenceScope.This;
                return at is not null;
            case "following":
                result = OccurrenceScope.Following;
                return at is not null;
            default:
                result = OccurrenceScope.All;
                return false;
        }
    }

    private static IResult BadScope() =>
        Problem(StatusCodes.Status400BadRequest, "scope must be all, this or following; this and following need the time of the occurrence (occurrence).", ErrorCodes.BadRequest);

    private static IResult OccurrenceNotFound() => Problem(StatusCodes.Status404NotFound, "The event has no such occurrence.", ErrorCodes.NotFound);

    // ----- guards -----

    private static IResult? Disabled(ICalendarBook book, MailCredentials credentials) =>
        book.Enabled && credentials.Kind == MailAuthKind.Password
            ? null
            : Problem(StatusCodes.Status404NotFound, "The calendar is not available here.", ErrorCodes.CalendarDisabled);

    private static IResult Unavailable() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "The calendar cannot be reached now. Try again later.", ErrorCodes.CalendarUnavailable);

    private static bool ValidId(string id) => id.Length is > 0 and <= 200 && id is not ("." or "..") && !id.Contains('/', StringComparison.Ordinal) && !id.Contains('\\', StringComparison.Ordinal) && !id.Any(char.IsControl);

    private static IResult NotFound() => Problem(StatusCodes.Status404NotFound, "There is no such event.", ErrorCodes.NotFound);

    private static IResult Changed() => Problem(StatusCodes.Status409Conflict, "The event was changed meanwhile. Open it again.", ErrorCodes.CalendarEventChanged);

    // ----- calls -----

    /// <summary>
    /// The times events happen in [<c>from</c>, <c>to</c>) (times with an offset, at most 62 days apart), earliest first. <c>timeZone</c> (an IANA name) is where events written
    /// without a zone are taken to be.
    /// </summary>
    private static async Task<IResult> RangeAsync(string? from, string? to, string? timeZone, HttpContext http, SessionService sessions, ICalendarBook book, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        var start = ReadWire(from, allDay: false);
        var end = ReadWire(to, allDay: false);
        if (start is null || end is null || end <= start || end - start > TimeSpan.FromDays(MaxRangeDays))
        {
            return Problem(StatusCodes.Status400BadRequest, $"from and to must be times with an offset, to after from, at most {MaxRangeDays} days apart.", ErrorCodes.BadRequest);
        }

        try
        {
            var entries = await book.RangeAsync(credentials, start.Value, end.Value, ZoneOf(timeZone), MaxItems + 1, cancellationToken);
            return Results.Ok(new CalendarRangeResponse([.. entries.Take(MaxItems).Select(ToItem)], entries.Count > MaxItems));
        }
        catch (CalendarUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> GetAsync(string id, string? timeZone, string? occurrence, HttpContext http, SessionService sessions, ICalendarBook book, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (!ValidId(id))
        {
            return NotFound();
        }

        try
        {
            if (!string.IsNullOrEmpty(occurrence))
            {
                return ReadOccurrence(occurrence) is { } at
                    ? Results.Ok(ToDto(await book.GetOccurrenceAsync(credentials, id, at, ZoneOf(timeZone), cancellationToken)))
                    : BadScope();
            }

            return Results.Ok(ToDto(await book.GetAsync(credentials, id, ZoneOf(timeZone), cancellationToken)));
        }
        catch (CalendarEventNotFoundException)
        {
            return NotFound();
        }
        catch (CalendarOccurrenceNotFoundException)
        {
            return OccurrenceNotFound();
        }
        catch (CalendarUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> CreateAsync(CalendarEventBody body, HttpContext http, SessionService sessions, ICalendarBook book, IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (ToInput(body, out var problem) is not { } input || input.Repeat == "keep")
        {
            return Problem(StatusCodes.Status400BadRequest, problem ?? "A new event cannot keep the rule of another.", ErrorCodes.BadRequest);
        }

        try
        {
            var made = await book.CreateAsync(credentials, input, ZoneOf(input.TimeZone), cancellationToken);
            audit.Record(new AuditEvent("calendar.create", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return Results.Created($"/api/v1/calendar/events/{Uri.EscapeDataString(made.Id)}", ToDto(made));
        }
        catch (CalendarEventChangedException)
        {
            return Changed();
        }
        catch (CalendarUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> UpdateAsync(string id, CalendarEventBody body, HttpContext http, SessionService sessions, ICalendarBook book, IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (!ValidId(id))
        {
            return NotFound();
        }

        if (ToInput(body, out var problem) is not { } input)
        {
            return Problem(StatusCodes.Status400BadRequest, problem!, ErrorCodes.BadRequest);
        }

        if (!TryScope(body.Scope, body.Occurrence, out var scope, out var at))
        {
            return BadScope();
        }

        try
        {
            var etag = string.IsNullOrEmpty(body.ETag) ? null : body.ETag;
            var changed = scope == OccurrenceScope.All
                ? await book.UpdateAsync(credentials, id, input, etag, ZoneOf(input.TimeZone), cancellationToken)
                : await book.UpdateOccurrenceAsync(credentials, id, at!.Value, scope, input, etag, ZoneOf(input.TimeZone), cancellationToken);
            audit.Record(new AuditEvent("calendar.update", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return Results.Ok(ToDto(changed));
        }
        catch (CalendarEventNotFoundException)
        {
            return NotFound();
        }
        catch (CalendarOccurrenceNotFoundException)
        {
            return OccurrenceNotFound();
        }
        catch (CalendarEventChangedException)
        {
            return Changed();
        }
        catch (CalendarUnavailableException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> DeleteAsync(string id, string? etag, string? scope, string? occurrence, string? timeZone, HttpContext http, SessionService sessions, ICalendarBook book, IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(book, credentials) is { } off)
        {
            return off;
        }

        if (!ValidId(id))
        {
            return NotFound();
        }

        if (!TryScope(scope, occurrence, out var kind, out var at))
        {
            return BadScope();
        }

        try
        {
            if (kind == OccurrenceScope.All)
            {
                await book.DeleteAsync(credentials, id, string.IsNullOrEmpty(etag) ? null : etag, cancellationToken);
            }
            else
            {
                await book.DeleteOccurrenceAsync(credentials, id, at!.Value, kind, string.IsNullOrEmpty(etag) ? null : etag, ZoneOf(timeZone), cancellationToken);
            }

            audit.Record(new AuditEvent("calendar.delete", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
            return Results.NoContent();
        }
        catch (CalendarEventNotFoundException)
        {
            return NotFound();
        }
        catch (CalendarOccurrenceNotFoundException)
        {
            return OccurrenceNotFound();
        }
        catch (CalendarEventChangedException)
        {
            return Changed();
        }
        catch (CalendarUnavailableException)
        {
            return Unavailable();
        }
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
