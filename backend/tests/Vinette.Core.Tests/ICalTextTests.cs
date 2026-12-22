using System.Globalization;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>
/// The exact texts Vinette writes (VIN-317): other programs read them, so a line that goes missing or changes its form is a fault even when Vinette itself
/// would still read the text back.
/// </summary>
public sealed class ICalTextTests
{
    private const string Me = "me@example.org";

    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static readonly DateTimeOffset Now = Utc("2026-11-01T12:00:00");

    private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\r\n"));

    private static string Calendar(string? method, params string[] lines) => Lines(
    [
        "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Vinette//Calendar//EN", .. method is null ? Array.Empty<string>() : ["METHOD:" + method],
        "BEGIN:VEVENT", .. lines, "END:VEVENT", "END:VCALENDAR",
    ]);

    private static CalendarEvent Meeting(
        bool allDay = false,
        string? zone = "Europe/Berlin",
        string? rule = "FREQ=WEEKLY;COUNT=3",
        string description = "Agenda; notes",
        string location = "Room 1",
        DateTimeOffset? recurrenceId = null,
        IReadOnlyList<DateTimeOffset>? skipped = null,
        CalendarPerson? organizer = null) => new(
            "u-1",
            4,
            "Sync, weekly",
            description,
            location,
            Utc(allDay ? "2026-11-02T00:00:00" : "2026-11-02T09:00:00"),
            Utc(allDay ? "2026-11-03T00:00:00" : "2026-11-02T10:00:00"),
            allDay,
            zone,
            rule is null ? null : ICalCodec.ParseRule(rule),
            false,
            rule,
            skipped ?? [],
            recurrenceId,
            "TENTATIVE",
            organizer ?? new CalendarPerson("olga@example.org", "Olga", null),
            [new CalendarPerson(Me, "Me", "ACCEPTED"), new CalendarPerson("bob@example.org", string.Empty, null), new CalendarPerson(string.Empty, "Nobody", null)]);

    [Fact]
    public void An_Accepted_Series_Goes_Into_The_Calendar_Line_For_Line()
    {
        var text = ICalCodec.WriteInvited(Meeting(skipped: [Utc("2026-11-09T09:00:00")]), "ME@example.org", "DECLINED", Now);

        Assert.Equal(
            Calendar(
                null,
                "UID:u-1", "DTSTAMP:20261101T120000Z", "SEQUENCE:4", "SUMMARY:Sync\\, weekly", "DESCRIPTION:Agenda\\; notes", "LOCATION:Room 1",
                "DTSTART;TZID=Europe/Berlin:20261102T100000", "DTEND;TZID=Europe/Berlin:20261102T110000", "RRULE:FREQ=WEEKLY;COUNT=3", "EXDATE:20261109T090000Z",
                "STATUS:TENTATIVE", "ORGANIZER;CN=\"Olga\":mailto:olga@example.org", "ATTENDEE;CN=\"Me\";PARTSTAT=DECLINED:mailto:me@example.org",
                "ATTENDEE:mailto:bob@example.org"),
            text);
    }

    [Fact]
    public void An_Accepted_Whole_Day_Occurrence_Is_Written_In_Dates_And_Adds_The_One_Who_Was_Not_Listed()
    {
        var e = Meeting(allDay: true, zone: null, rule: null, description: string.Empty, location: string.Empty, recurrenceId: Utc("2026-11-09T00:00:00"),
            skipped: [Utc("2026-11-16T00:00:00")], organizer: new CalendarPerson(string.Empty, "Ghost", null));

        var text = ICalCodec.WriteInvited(e, "alias@example.org", "ACCEPTED", Now);

        Assert.Equal(
            Calendar(
                null,
                "UID:u-1", "DTSTAMP:20261101T120000Z", "SEQUENCE:4", "SUMMARY:Sync\\, weekly", "DTSTART;VALUE=DATE:20261102", "DTEND;VALUE=DATE:20261103",
                "EXDATE;VALUE=DATE:20261116", "RECURRENCE-ID;VALUE=DATE:20261109", "STATUS:TENTATIVE",
                "ATTENDEE;CN=\"Me\";PARTSTAT=ACCEPTED:mailto:me@example.org", "ATTENDEE:mailto:bob@example.org",
                "ATTENDEE;PARTSTAT=ACCEPTED:mailto:alias@example.org"),
            text);
    }

    [Fact]
    public void An_Accepted_Event_Without_A_Zone_Is_Written_In_Utc_With_Its_Occurrence()
    {
        var text = ICalCodec.WriteInvited(Meeting(zone: null, rule: null, recurrenceId: Utc("2026-11-09T09:00:00")), Me, "ACCEPTED", Now);

        Assert.Contains(Lines("DTSTART:20261102T090000Z", "DTEND:20261102T100000Z", "RECURRENCE-ID:20261109T090000Z"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("RRULE", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Reply_Is_Written_Line_For_Line()
    {
        var text = ICalCodec.WriteReply(Meeting(), Me, "Me", "DECLINED", Now);

        Assert.Equal(
            Calendar(
                "REPLY",
                "UID:u-1", "DTSTAMP:20261101T120000Z", "SEQUENCE:4", "DTSTART:20261102T090000Z", "SUMMARY:Sync\\, weekly",
                "ORGANIZER;CN=\"Olga\":mailto:olga@example.org", "ATTENDEE;CN=\"Me\";PARTSTAT=DECLINED:mailto:me@example.org"),
            text);
    }

    [Fact]
    public void A_Reply_To_One_Occurrence_Names_It_As_A_Date_Or_A_Time()
    {
        var day = ICalCodec.WriteReply(Meeting(allDay: true, recurrenceId: Utc("2026-11-09T00:00:00"), organizer: new CalendarPerson(string.Empty, "Ghost", null)), Me, string.Empty, "ACCEPTED", Now);
        var timed = ICalCodec.WriteReply(Meeting(recurrenceId: Utc("2026-11-09T09:00:00")), Me, string.Empty, "ACCEPTED", Now);

        Assert.Contains(Lines("RECURRENCE-ID;VALUE=DATE:20261109", "DTSTART;VALUE=DATE:20261102"), day, StringComparison.Ordinal);
        Assert.DoesNotContain("ORGANIZER", day, StringComparison.Ordinal);
        Assert.Contains(Lines("RECURRENCE-ID:20261109T090000Z", "DTSTART:20261102T090000Z"), timed, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Request_Is_Written_Line_For_Line()
    {
        var e = Meeting();

        var text = ICalCodec.WriteNotice(e, "REQUEST", [], Now);

        Assert.Equal(
            Calendar(
                "REQUEST",
                "UID:u-1", "DTSTAMP:20261101T120000Z", "SEQUENCE:4", "SUMMARY:Sync\\, weekly", "DESCRIPTION:Agenda\\; notes", "LOCATION:Room 1",
                "DTSTART;TZID=Europe/Berlin:20261102T100000", "DTEND;TZID=Europe/Berlin:20261102T110000", "RRULE:FREQ=WEEKLY;COUNT=3", "STATUS:CONFIRMED",
                "ORGANIZER;CN=\"Olga\":mailto:olga@example.org", "ATTENDEE;CN=\"Me\";PARTSTAT=ACCEPTED:mailto:me@example.org",
                "ATTENDEE;PARTSTAT=NEEDS-ACTION:mailto:bob@example.org"),
            text);
    }

    [Fact]
    public void A_Cancellation_Of_A_Whole_Day_Event_Names_Only_Those_It_Is_For()
    {
        var e = Meeting(allDay: true, rule: null, description: string.Empty, location: string.Empty, organizer: new CalendarPerson(string.Empty, string.Empty, null));

        var text = ICalCodec.WriteNotice(e, "CANCEL", [new CalendarPerson("bob@example.org", "Bob", "DECLINED")], Now);

        Assert.Equal(
            Calendar(
                "CANCEL",
                "UID:u-1", "DTSTAMP:20261101T120000Z", "SEQUENCE:4", "SUMMARY:Sync\\, weekly", "DTSTART;VALUE=DATE:20261102", "DTEND;VALUE=DATE:20261103",
                "STATUS:CANCELLED", "ATTENDEE;CN=\"Bob\";PARTSTAT=DECLINED:mailto:bob@example.org"),
            text);
    }

    [Theory]
    [InlineData("Europe/Berlin", null)]
    [InlineData(null, "FREQ=DAILY")]
    public void A_Notice_Is_In_Utc_Unless_It_Is_A_Series_With_A_Zone(string? zone, string? rule)
    {
        var text = ICalCodec.WriteNotice(Meeting(zone: zone, rule: rule), "REQUEST", [], Now);

        Assert.Contains(Lines("DTSTART:20261102T090000Z", "DTEND:20261102T100000Z"), text, StringComparison.Ordinal);
    }

    // ----- the user's own events -----

    private static CalendarEventInput Input(string repeat = "none", IReadOnlyList<string>? guests = null, bool allDay = false, string? zone = null, DateTimeOffset? end = null) =>
        new(" Dentist ", "Bring it", " Main St ", Utc("2026-11-20T09:00:00"), end ?? Utc("2026-11-20T10:00:00"), allDay, zone, repeat, Attendees: guests);

    [Fact]
    public void A_New_Event_With_A_Guest_Is_Written_Line_For_Line()
    {
        var text = ICalCodec.Write("u", Input(guests: ["bob@example.org"]), now: Now, organizer: Me);

        Assert.Equal(
            Calendar(
                null,
                "UID:u", "DTSTAMP:20261101T120000Z", "SEQUENCE:0", "SUMMARY:Dentist", "DESCRIPTION:Bring it", "LOCATION:Main St", "DTSTART:20261120T090000Z",
                "DTEND:20261120T100000Z", "ORGANIZER:mailto:me@example.org", "ATTENDEE;RSVP=TRUE;PARTSTAT=NEEDS-ACTION:mailto:bob@example.org"),
            text);
    }

    [Fact]
    public void A_Single_Event_Is_Written_In_Utc_Even_With_A_Zone()
    {
        var text = ICalCodec.Write("u", Input(zone: "Europe/Berlin"), now: Now);

        Assert.Contains(Lines("DTSTART:20261120T090000Z", "DTEND:20261120T100000Z"), text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("monthly")]
    public void A_Series_Is_Written_In_Its_Zone_With_Both_Ends(string repeat)
    {
        var text = ICalCodec.Write("u", Input(repeat, zone: "Europe/Berlin"), now: Now);

        Assert.Contains(Lines("DTSTART;TZID=Europe/Berlin:20261120T100000", "DTEND;TZID=Europe/Berlin:20261120T110000"), text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Whole_Day_Event_Lasts_At_Least_Its_Day()
    {
        var text = ICalCodec.Write("u", Input(allDay: true, end: Utc("2026-11-20T09:00:00")), now: Now);

        Assert.Contains(Lines("DTSTART;VALUE=DATE:20261120", "DTEND;VALUE=DATE:20261121"), text, StringComparison.Ordinal);
    }

    // A stored event with what other programs put into it: a zone, a to-do, and an e-mail alarm that has its own guests, title and sequence number.
    private static readonly string[] AlarmBlock =
    [
        "BEGIN:VALARM", "ACTION:EMAIL", "SUMMARY:Alarm mail", "DESCRIPTION:Alarm body", "ATTENDEE:mailto:alarm-target@example.org",
        "ORGANIZER:mailto:alarm-boss@example.org", "SEQUENCE:99", "TRIGGER:-PT5M", "END:VALARM",
    ];

    private static string Stored(string organizer = Me) => Lines(
    [
        "BEGIN:VCALENDAR", "VERSION:2.0", "BEGIN:VTIMEZONE", "TZID:X", "END:VTIMEZONE",
        "BEGIN:VEVENT", "UID:k", "SEQUENCE:2", "SUMMARY:Old", "DTSTART:20261120T090000Z", "DURATION:PT1H", "RRULE:FREQ=WEEKLY",
        "ORGANIZER;CN=Boss:mailto:" + organizer, "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bob@example.org", .. AlarmBlock, "END:VEVENT",
        "BEGIN:VTODO", "UID:todo", "END:VTODO", "END:VCALENDAR",
    ]);

    [Fact]
    public void A_Change_Touches_Only_The_Events_Own_Lines_And_Never_Those_Of_An_Alarm()
    {
        var text = ICalCodec.Write("k", Input("keep", ["bob@example.org", "carol@example.org"]), Stored(), Now, Me);

        Assert.Equal(
            Lines(
            [
                "BEGIN:VCALENDAR", "VERSION:2.0", "BEGIN:VTIMEZONE", "TZID:X", "END:VTIMEZONE",
                "BEGIN:VEVENT", "UID:k", "DTSTAMP:20261101T120000Z", "SEQUENCE:3", "SUMMARY:Dentist", "DESCRIPTION:Bring it", "LOCATION:Main St",
                "DTSTART:20261120T090000Z", "DTEND:20261120T100000Z", "RRULE:FREQ=WEEKLY", .. AlarmBlock,
                "ORGANIZER;CN=Boss:mailto:me@example.org", "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bob@example.org",
                "ATTENDEE;RSVP=TRUE;PARTSTAT=NEEDS-ACTION:mailto:carol@example.org", "END:VEVENT",
                "BEGIN:VTODO", "UID:todo", "END:VTODO", "END:VCALENDAR",
            ]),
            text);
    }

    [Fact]
    public void Taking_All_Guests_Away_Leaves_The_Guests_Of_The_Alarm()
    {
        var text = ICalCodec.Write("k", Input("keep", []), Stored(), Now, Me);

        Assert.Contains(Lines(AlarmBlock), text, StringComparison.Ordinal);
        Assert.DoesNotContain("bob@example.org", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Boss", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)] // cut off in the middle of the event
    [InlineData(false)] // no first line
    public void A_Text_That_Cannot_Be_Taken_Apart_Is_Written_Anew(bool cutOff)
    {
        var broken = cutOff ? Stored().Split("END:VALARM")[0] : Stored().Replace("BEGIN:VCALENDAR\r\n", string.Empty, StringComparison.Ordinal);

        var text = ICalCodec.Write("k", Input(), broken, Now);

        Assert.StartsWith(Lines("BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Vinette//Calendar//EN", "BEGIN:VEVENT"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("VTIMEZONE", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Text_Of_Changed_Occurrences_Only_Is_Written_Anew()
    {
        var overrides = Lines("BEGIN:VCALENDAR", "BEGIN:VEVENT", "UID:k", "RECURRENCE-ID:20261120T090000Z", "SUMMARY:Moved", "END:VEVENT", "END:VCALENDAR");

        var text = ICalCodec.Write("k", Input(), overrides, Now);

        Assert.DoesNotContain("Moved", text, StringComparison.Ordinal);
        Assert.Contains("SUMMARY:Dentist", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Series_That_Becomes_A_Single_Event_Loses_Its_Changed_Occurrences_Wherever_They_Stand(bool before)
    {
        string[] master = ["BEGIN:VEVENT", "UID:k", "SUMMARY:Series", "DTSTART:20261120T090000Z", "RRULE:FREQ=WEEKLY", "END:VEVENT"];
        string[] changed = ["BEGIN:VEVENT", "UID:k", "RECURRENCE-ID:20261127T090000Z", "SUMMARY:Moved", "DTSTART:20261127T100000Z", "END:VEVENT"];
        var stored = Lines(["BEGIN:VCALENDAR", .. before ? changed : master, .. before ? master : changed, "END:VCALENDAR"]);

        var text = ICalCodec.Write("k", Input(), stored, Now);

        var only = Assert.Single(ICalCodec.Parse(text)!.Events);
        Assert.Equal("Dentist", only.Summary);
    }

    [Fact]
    public void An_Answer_Changes_The_Line_Of_That_Guest_Only()
    {
        var text = Lines("BEGIN:VCALENDAR", "ORGANIZER:mailto:me@example.org", "ATTENDEE;CN=Bob:mailto:bob@example.org", "ATTENDEE:mailto:carol@example.org", "END:VCALENDAR");

        var taken = ICalCodec.SetAttendeeAnswer(text, Me, "bob@example.org", "TENTATIVE");

        Assert.Equal(
            Lines("BEGIN:VCALENDAR", "ORGANIZER:mailto:me@example.org", "ATTENDEE;CN=\"Bob\";PARTSTAT=TENTATIVE:mailto:bob@example.org", "ATTENDEE:mailto:carol@example.org", "END:VCALENDAR"),
            taken);
    }
}
