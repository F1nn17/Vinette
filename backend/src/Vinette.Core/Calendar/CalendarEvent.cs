namespace Vinette.Core.Calendar;

/// <summary>A person of an event: the organizer or an attendee.</summary>
/// <param name="Address">The e-mail address (from <c>mailto:</c>), lower case as written; empty if the event names none.</param>
/// <param name="Name">The name to show (<c>CN</c>); empty if none.</param>
/// <param name="PartStat">The answer of an attendee: <c>NEEDS-ACTION</c>, <c>ACCEPTED</c>, <c>DECLINED</c>, <c>TENTATIVE</c> (upper case); null for the organizer or if not said.</param>
public sealed record CalendarPerson(string Address, string Name, string? PartStat);

/// <summary>
/// How an event repeats: the rule of <c>RRULE</c> in the part Vinette understands. A rule outside that part (hours, minutes, week numbers, year days, positions in
/// a set) leaves <see cref="Recurrence"/> null and <see cref="CalendarEvent.RepeatsUnsupported"/> true: the event is then shown once, at its first time.
/// </summary>
/// <param name="Frequency"><c>DAILY</c>, <c>WEEKLY</c>, <c>MONTHLY</c> or <c>YEARLY</c>.</param>
/// <param name="Interval">Every how many days, weeks, months or years (1 or more).</param>
/// <param name="Count">How many times in all; null if not limited by number.</param>
/// <param name="Until">The last moment of the series (an instant); null if not limited by date.</param>
/// <param name="UntilIsDate">Whether the end was given as a date (the whole day counts).</param>
/// <param name="ByDay">The days of the week (0 = Sunday … 6 = Saturday), each with an ordinal (1 = first, -1 = last) or 0 for every one.</param>
/// <param name="ByMonthDay">The days of the month (negative counts from the end).</param>
/// <param name="ByMonth">The months (1 to 12).</param>
/// <param name="WeekStart">The first day of the week (0 = Sunday … 6 = Saturday); Monday if not said.</param>
public sealed record RecurrenceRule(
    string Frequency,
    int Interval,
    int? Count,
    DateTimeOffset? Until,
    bool UntilIsDate,
    IReadOnlyList<(int Day, int Ordinal)> ByDay,
    IReadOnlyList<int> ByMonthDay,
    IReadOnlyList<int> ByMonth,
    int WeekStart);

/// <summary>
/// One <c>VEVENT</c>, as Vinette reads it. Times are instants; an all-day event has <see cref="AllDay"/> and starts at midnight (UTC) of its first date and
/// ends at midnight (UTC) of the day after its last, so the dates are the dates of <see cref="Start"/> and <see cref="End"/> in UTC.
/// </summary>
/// <param name="Uid">The identity of the event, the same in every copy and every answer.</param>
/// <param name="Sequence">The version number the organizer counts up with every change.</param>
/// <param name="Summary">The title.</param>
/// <param name="Description">The description (text).</param>
/// <param name="Location">The place.</param>
/// <param name="Start">The start.</param>
/// <param name="End">The end (exclusive); equal to the start for an event with no length.</param>
/// <param name="AllDay">Whether it is a whole-day event (dates, no times).</param>
/// <param name="TimeZone">The time zone the times were written in (its id on this machine); null for UTC and for all-day events. Repeats are counted in it.</param>
/// <param name="Recurrence">The repeat rule; null for a single event.</param>
/// <param name="RepeatsUnsupported">The event has a repeat rule that Vinette cannot expand (it is shown once).</param>
/// <param name="RuleText">The repeat rule as written (<c>FREQ=WEEKLY;BYDAY=MO</c>), kept so that a copy of the event keeps it; null for a single event.</param>
/// <param name="ExceptionDates">The instants of the series that are left out (<c>EXDATE</c>).</param>
/// <param name="RecurrenceId">For one changed occurrence of a series: the start that it replaces; null otherwise.</param>
/// <param name="Status"><c>CONFIRMED</c>, <c>TENTATIVE</c> or <c>CANCELLED</c> (upper case); <c>CONFIRMED</c> if not said.</param>
/// <param name="Organizer">The organizer; null if the event names none (an event of one's own).</param>
/// <param name="Attendees">The attendees, at most <see cref="ICalCodec.MaxAttendees"/>.</param>
/// <param name="ReminderMinutes">How many minutes before the start the first plain reminder (a <c>VALARM</c> that shows or sounds, set relative to the start) fires; 0 at the start; null if the event has none.</param>
/// <param name="OtherAlarms">The event has alarms besides that one (e-mail, after the end, at a fixed time, several): they are left as they are when the event is changed.</param>
public sealed record CalendarEvent(
    string Uid,
    int Sequence,
    string Summary,
    string Description,
    string Location,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay,
    string? TimeZone,
    RecurrenceRule? Recurrence,
    bool RepeatsUnsupported,
    string? RuleText,
    IReadOnlyList<DateTimeOffset> ExceptionDates,
    DateTimeOffset? RecurrenceId,
    string Status,
    CalendarPerson? Organizer,
    IReadOnlyList<CalendarPerson> Attendees,
    int? ReminderMinutes = null,
    bool OtherAlarms = false)
{
    /// <summary>Whether the event is called off.</summary>
    public bool Cancelled => Status == "CANCELLED";
}

/// <summary>What an iCalendar text holds: the method (for a mail) and the events.</summary>
/// <param name="Method">The iTIP method (<c>REQUEST</c>, <c>REPLY</c>, <c>CANCEL</c>, <c>PUBLISH</c> …, upper case); null for a calendar file with none.</param>
/// <param name="Events">The events, in the order of the text (a series and its changed occurrences each as their own item).</param>
public sealed record CalendarFile(string? Method, IReadOnlyList<CalendarEvent> Events);

/// <summary>One time an event happens: the event with the start and end of this occurrence.</summary>
/// <param name="Event">The event (for a changed occurrence, the changed one).</param>
/// <param name="Start">The start of this occurrence.</param>
/// <param name="End">The end of this occurrence.</param>
/// <param name="Repeating">Whether it belongs to a series.</param>
public sealed record CalendarOccurrence(CalendarEvent Event, DateTimeOffset Start, DateTimeOffset End, bool Repeating);

/// <summary>What a user writes for an event of their own calendar.</summary>
/// <param name="Summary">The title (required).</param>
/// <param name="Description">The description.</param>
/// <param name="Location">The place.</param>
/// <param name="Start">The start.</param>
/// <param name="End">The end (exclusive; for an all-day event the midnight after the last day).</param>
/// <param name="AllDay">Whether it is a whole-day event.</param>
/// <param name="TimeZone">The time zone of the user (an IANA name), used to keep a repeating event at the same local time through the change of summer time; may be null for a single event.</param>
/// <param name="Repeat"><c>none</c>, <c>daily</c>, <c>weekly</c>, <c>monthly</c>, <c>yearly</c>; or <c>keep</c>: leave the repeat rule of the event as it is (a change of an event with a rule Vinette does not edit).</param>
/// <param name="ReminderMinutes">The reminder: null leaves the alarms of the event as they are (a new event gets none), <see cref="CalendarEventInput.NoReminder"/> takes the plain reminder away, 0 or more fires that many minutes before the start.</param>
/// <param name="Attendees">The addresses of the people invited (VIN-266): null leaves the attendees of the event as they are, a list (empty takes them all away) replaces them; the user is the organizer then.</param>
/// <param name="Calendar">For a new event: the calendar it goes into (<see cref="CalendarInfo.Id"/>); null is the first one.</param>
public sealed record CalendarEventInput(string Summary, string Description, string Location, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string? TimeZone, string Repeat, int? ReminderMinutes = null, IReadOnlyList<string>? Attendees = null, string? Calendar = null)
{
    public const int MaxSummary = 500;

    public const int MaxDescription = 20_000;

    public const int MaxLocation = 500;

    /// <summary>The value of <see cref="ReminderMinutes"/> that takes the plain reminder away.</summary>
    public const int NoReminder = -1;

    /// <summary>The longest lead of a reminder: four weeks, in minutes.</summary>
    public const int MaxReminderMinutes = 40_320;

    /// <summary>The most people one event can invite from here (the list is also what a mail is sent for, so it is kept small).</summary>
    public const int MaxGuests = 20;

    public static readonly IReadOnlyList<string> Repeats = ["none", "daily", "weekly", "monthly", "yearly", "keep"];

    /// <summary>Whether the input can be written; the reason if not.</summary>
    public bool IsValid(out string? problem)
    {
        if (string.IsNullOrWhiteSpace(Summary) || Summary.Length > MaxSummary)
        {
            problem = $"The title is required, at most {MaxSummary} characters.";
        }
        else if (Description.Length > MaxDescription || Location.Length > MaxLocation)
        {
            problem = $"The description can have at most {MaxDescription} characters and the place {MaxLocation}.";
        }
        else if (End < Start)
        {
            problem = "The event cannot end before it starts.";
        }
        else if (End - Start > TimeSpan.FromDays(366))
        {
            problem = "An event can be at most a year long.";
        }
        else if (!Repeats.Contains(Repeat))
        {
            problem = "repeat must be none, daily, weekly, monthly, yearly or keep.";
        }
        else if (ReminderMinutes is < NoReminder or > MaxReminderMinutes)
        {
            problem = $"The reminder must be {NoReminder} (none) or 0 to {MaxReminderMinutes} minutes before the start.";
        }
        else if (Attendees is { } guests && !GuestsAreValid(guests))
        {
            problem = $"The guests must be at most {MaxGuests} different mail addresses.";
        }
        else if (Calendar is { } calendar && (calendar.Length is 0 or > 200 || calendar.Any(char.IsControl)))
        {
            problem = "The calendar is not a calendar.";
        }
        else if (TimeZone is not null && ICalCodec.FindZone(TimeZone) is null)
        {
            problem = "The time zone is not known.";
        }
        else
        {
            problem = null;
            return true;
        }

        return false;
    }

    /// <summary>The address as written for a guest: trimmed, plain (<c>name@host</c>, no spaces, quotes or line breaks), at most 254 characters.</summary>
    public static bool IsGuestAddress(string address) =>
        address.Length is > 2 and <= 254 && address.Count(c => c == '@') == 1 && address[0] != '@' && address[^1] != '@'
        && !address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '"' or '<' or '>' or ',' or ';' or ':' or '\\' or '(' or ')' or '[' or ']')
        && address[(address.IndexOf('@', StringComparison.Ordinal) + 1)..].Contains('.', StringComparison.Ordinal);

    private static bool GuestsAreValid(IReadOnlyList<string> guests) =>
        guests.Count <= MaxGuests && guests.All(IsGuestAddress) && guests.Select(g => g.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() == guests.Count;
}

/// <summary>A calendar of the user on the calendar server (VIN-267).</summary>
/// <param name="Id">How the calendar is addressed in the API: the name of its collection.</param>
/// <param name="Name">The name the user gave it (the collection's name if it has none).</param>
/// <param name="Color">The colour the server keeps for it (<c>#RRGGBB</c>), or empty.</param>
public sealed record CalendarInfo(string Id, string Name, string Color);
