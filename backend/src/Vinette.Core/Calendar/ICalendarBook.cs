using Vinette.Core.Mail;

namespace Vinette.Core.Calendar;

/// <summary>The calendar is not there: not set up, or its server could not be reached or turned the sign-in away. Nothing was changed.</summary>
public sealed class CalendarUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The event was changed by someone else since the version the change started from (precondition failed).</summary>
public sealed class CalendarEventChangedException() : Exception("The event was changed meanwhile.");

/// <summary>The event is not in the calendar.</summary>
public sealed class CalendarEventNotFoundException() : Exception("There is no such event.");

/// <summary>An event of the calendar as it is stored: the server's name for it and its version, with the events its text holds (the series and its changed occurrences).</summary>
/// <param name="Id">How the event is addressed in the API (the name of the resource on the server).</param>
/// <param name="ETag">The version; send it back with a change or a deletion.</param>
/// <param name="Master">The event itself (for a series, the series).</param>
/// <param name="Text">The stored iCalendar text.</param>
public sealed record StoredEvent(string Id, string? ETag, CalendarEvent Master, string Text);

/// <summary>One time of an event in a range of the calendar.</summary>
/// <param name="Id">The event this belongs to.</param>
/// <param name="ETag">The version of the event.</param>
/// <param name="Occurrence">The time and the event as it is then.</param>
/// <param name="Calendar">The calendar the event is in (<see cref="CalendarInfo.Id"/>).</param>
public sealed record CalendarEntry(string Id, string? ETag, CalendarOccurrence Occurrence, string Calendar = "");

/// <summary>The times found in a range of the calendar.</summary>
/// <param name="Entries">The times, earliest first.</param>
/// <param name="Truncated">Whether the answer is not all there is: more resources than the limit were found, or the steps for opening repeating events (<see cref="ExpansionBudget"/>) ran out.</param>
public sealed record CalendarRange(IReadOnlyList<CalendarEntry> Entries, bool Truncated = false);

/// <summary>The calendar asked for is none of the user's calendars.</summary>
public sealed class CalendarNotFoundException() : Exception("There is no such calendar.");

/// <summary>The occurrence asked for is not one of the times of the event (it is single, or the series has no such time, or leaves it out).</summary>
public sealed class CalendarOccurrenceNotFoundException() : Exception("The event has no such occurrence.");

/// <summary>What became of an invitation that was put into the calendar.</summary>
public enum InvitationSaved
{
    /// <summary>It is in the calendar now (new, or in place of an older version of the same event).</summary>
    Saved,

    /// <summary>The calendar is not set up here, or not for this sign-in.</summary>
    NoCalendar,

    /// <summary>The calendar server could not be reached or refused it; the answer to the organizer was sent all the same.</summary>
    Failed,
}

/// <summary>
/// The calendar of a mailbox, kept on a CalDAV server of the administrator (ADR-0026, as the address book is on CardDAV, ADR-0023). Vinette keeps no events of
/// its own. All calls are made as the signed-in mailbox.
/// </summary>
public interface ICalendarBook
{
    /// <summary>Whether the calendar is set up on this installation.</summary>
    bool Enabled { get; }

    /// <summary>The calendars of the user on the server, in the order the server gives them; the first is the one events go to unless another is asked for (VIN-267).</summary>
    Task<IReadOnlyList<CalendarInfo>> CalendarsAsync(MailCredentials credentials, CancellationToken cancellationToken);

    /// <summary>
    /// The times events happen in [<paramref name="rangeStart"/>, <paramref name="rangeEnd"/>), earliest first, at most <paramref name="max"/>, in the calendars named by <paramref name="calendars"/>
    /// (null: in all of them). Times written without a zone are taken in <paramref name="zone"/>.
    /// </summary>
    Task<CalendarRange> RangeAsync(MailCredentials credentials, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, TimeZoneInfo zone, int max, IReadOnlyCollection<string>? calendars, CancellationToken cancellationToken);

    /// <summary>One event.</summary>
    /// <exception cref="CalendarEventNotFoundException">There is none with this id.</exception>
    Task<StoredEvent> GetAsync(MailCredentials credentials, string id, TimeZoneInfo zone, CancellationToken cancellationToken);

    /// <summary>Makes an event.</summary>
    Task<StoredEvent> CreateAsync(MailCredentials credentials, CalendarEventInput input, TimeZoneInfo zone, CancellationToken cancellationToken);

    /// <summary>Changes an event; what its text holds besides the fields of <see cref="CalendarEventInput"/> (alarms, attendees, other properties) stays.</summary>
    /// <param name="etag">The version the change started from; null changes whatever version is there.</param>
    /// <exception cref="CalendarEventChangedException">The event is no longer at <paramref name="etag"/>.</exception>
    Task<StoredEvent> UpdateAsync(MailCredentials credentials, string id, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken);

    /// <summary>The event of a series at one of its times: the changed occurrence if there is one, otherwise the series at that time (VIN-262).</summary>
    /// <exception cref="CalendarEventNotFoundException">There is no event with this id.</exception>
    /// <exception cref="CalendarOccurrenceNotFoundException">The event has no occurrence at this time.</exception>
    Task<StoredEvent> GetOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, TimeZoneInfo zone, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the occurrence of a series at <paramref name="occurrence"/> (<see cref="OccurrenceScope.This"/>) or this and the later ones (<see cref="OccurrenceScope.Following"/>, which
    /// ends the series before it and starts a new event with the input; the returned event is that new one). <see cref="OccurrenceScope.All"/> is <see cref="UpdateAsync"/>.
    /// </summary>
    /// <exception cref="CalendarOccurrenceNotFoundException">The event has no occurrence at this time, or the input does not fit it (whole-day against timed).</exception>
    Task<StoredEvent> UpdateOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the occurrence at <paramref name="occurrence"/> (<see cref="OccurrenceScope.This"/>) or this and the later ones (<see cref="OccurrenceScope.Following"/>; from the first time on,
    /// the whole event goes).
    /// </summary>
    /// <exception cref="CalendarOccurrenceNotFoundException">The event has no occurrence at this time.</exception>
    Task DeleteOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken);

    /// <summary>Deletes an event.</summary>
    Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken);

    /// <summary>
    /// Puts an invitation into the calendar, with the answer of the user in its list of attendees; an event with the same <c>UID</c> that is there is replaced (an update of
    /// the meeting). Never throws for an unreachable server: it is reported.
    /// </summary>
    Task<InvitationSaved> SaveInvitationAsync(MailCredentials credentials, CalendarEvent invitation, string myAddress, string partStat, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the answer of an invited person (VIN-266) into the event of the user that has this UID, if the user organizes it and the person is among its attendees: the
    /// attendee's <c>PARTSTAT</c> becomes <paramref name="partStat"/>. False if there is no such event, the user is not its organizer, or the person was not invited.
    /// </summary>
    Task<bool> ApplyReplyAsync(MailCredentials credentials, string uid, string attendee, string partStat, CancellationToken cancellationToken);

    /// <summary>Takes the event with this <c>UID</c> out of the calendar if it is there (a called-off meeting, or a declined one). False if the server could not be reached.</summary>
    Task<bool> RemoveByUidAsync(MailCredentials credentials, string uid, CancellationToken cancellationToken);
}
