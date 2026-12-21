using System.Globalization;
using System.Text;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

public sealed class ICalCodecTests
{
    private static string Ics(string events, string? method = null) =>
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\n" + (method is null ? string.Empty : "METHOD:" + method + "\r\n") + events + "END:VCALENDAR\r\n";

    private static string Event(params string[] lines) => "BEGIN:VEVENT\r\n" + string.Join("\r\n", lines) + "\r\nEND:VEVENT\r\n";

    private static CalendarEvent One(string text, TimeZoneInfo? zone = null) => ICalCodec.Parse(text, zone)!.Events.Single();

    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    // ----- reading -----

    [Fact]
    public void A_Single_Event_Is_Read_With_Its_Text_People_And_Times()
    {
        var e = One(Ics(Event(
            "UID:abc-1",
            "SEQUENCE:2",
            "SUMMARY:Planning\\, part 1",
            "DESCRIPTION:Line one\\nLine two\\; done",
            "LOCATION:Room 4",
            "DTSTART:20261120T090000Z",
            "DTEND:20261120T100000Z",
            "ORGANIZER;CN=\"Olga Boss\":mailto:olga@example.org",
            "ATTENDEE;CN=Me;PARTSTAT=ACCEPTED:mailto:me@example.org",
            "ATTENDEE:mailto:other@example.org"), "REQUEST"));

        Assert.Equal("abc-1", e.Uid);
        Assert.Equal(2, e.Sequence);
        Assert.Equal("Planning, part 1", e.Summary);
        Assert.Equal("Line one\nLine two; done", e.Description);
        Assert.Equal("Room 4", e.Location);
        Assert.Equal(Utc("2026-11-20T09:00:00"), e.Start);
        Assert.Equal(Utc("2026-11-20T10:00:00"), e.End);
        Assert.False(e.AllDay);
        Assert.Null(e.TimeZone);
        Assert.Equal(new CalendarPerson("olga@example.org", "Olga Boss", null), e.Organizer);
        Assert.Equal(2, e.Attendees.Count);
        Assert.Equal("ACCEPTED", e.Attendees[0].PartStat);
        Assert.Equal("NEEDS-ACTION", e.Attendees[1].PartStat);
    }

    [Fact]
    public void The_Method_Is_Read_From_The_Calendar()
    {
        var file = ICalCodec.Parse(Ics(Event("UID:1", "DTSTART:20261120T090000Z"), "cancel"))!;

        Assert.Equal("CANCEL", file.Method);
    }

    [Theory]
    [InlineData("20261120T100000", "2026-11-20T09:00:00")] // winter: UTC+1
    [InlineData("20260720T100000", "2026-07-20T08:00:00")] // summer: UTC+2
    public void A_Time_In_A_Zone_Becomes_The_Instant_Of_That_Zone(string local, string utc)
    {
        var e = One(Ics(Event("UID:1", "DTSTART;TZID=Europe/Berlin:" + local, "DTEND;TZID=Europe/Berlin:" + local)));

        Assert.Equal(Utc(utc), e.Start);
        Assert.Equal("Europe/Berlin", e.TimeZone);
    }

    [Fact]
    public void A_Zone_Spelled_With_A_Path_Is_Found()
    {
        var e = One(Ics(Event("UID:1", "DTSTART;TZID=/mozilla.org/20050126_1/Europe/Berlin:20261120T100000")));

        Assert.Equal(Utc("2026-11-20T09:00:00"), e.Start);
    }

    [Fact]
    public void A_Floating_Time_And_An_Unknown_Zone_Are_Taken_In_The_Zone_Of_The_Reader()
    {
        var berlin = ICalCodec.FindZone("Europe/Berlin")!;

        var floating = One(Ics(Event("UID:1", "DTSTART:20261120T100000")), berlin);
        var unknown = One(Ics(Event("UID:1", "DTSTART;TZID=Nowhere/Land:20261120T100000")), berlin);

        Assert.Equal(Utc("2026-11-20T09:00:00"), floating.Start);
        Assert.Equal(Utc("2026-11-20T09:00:00"), unknown.Start);
    }

    [Theory]
    [InlineData("Europe")]
    [InlineData("Europe/")]
    [InlineData("/Europe")]
    [InlineData("../etc")]
    [InlineData("..")]
    [InlineData("America")]
    [InlineData("posix")]
    public void A_Zone_Name_That_Is_A_Directory_Or_A_Path_Is_Not_A_Zone_And_Does_Not_Throw(string id)
    {
        // On Linux a directory of /usr/share/zoneinfo is "found" by the system but cannot be read as a zone: it must read as unknown, never as an error.
        Assert.Null(Record.Exception(() => ICalCodec.FindZone(id)));

        var berlin = ICalCodec.FindZone("Europe/Berlin")!;
        var e = One(Ics(Event("UID:1", "DTSTART;TZID=" + id + ":20261120T100000")), berlin);
        Assert.Equal(Utc("2026-11-20T09:00:00"), e.Start);
    }

    [Fact]
    public void An_Empty_Or_Very_Long_Zone_Name_Is_Not_A_Zone()
    {
        Assert.Null(ICalCodec.FindZone(""));
        Assert.Null(ICalCodec.FindZone(new string('a', 5000)));
    }

    [Fact]
    public void A_Whole_Day_Event_Starts_At_Midnight_And_Ends_After_Its_Last_Day()
    {
        var e = One(Ics(Event("UID:1", "DTSTART;VALUE=DATE:20261224", "DTEND;VALUE=DATE:20261226")));

        Assert.True(e.AllDay);
        Assert.Null(e.TimeZone);
        Assert.Equal(Utc("2026-12-24T00:00:00"), e.Start);
        Assert.Equal(Utc("2026-12-26T00:00:00"), e.End);
    }

    [Fact]
    public void A_Whole_Day_Event_Without_An_End_Lasts_One_Day()
    {
        var e = One(Ics(Event("UID:1", "DTSTART;VALUE=DATE:20261224")));

        Assert.Equal(Utc("2026-12-25T00:00:00"), e.End);
    }

    [Theory]
    [InlineData("PT1H30M", 90)]
    [InlineData("P1D", 1440)]
    [InlineData("P1W", 10080)]
    [InlineData("PT45M", 45)]
    public void A_Duration_Gives_The_End(string duration, int minutes)
    {
        var e = One(Ics(Event("UID:1", "DTSTART:20261120T090000Z", "DURATION:" + duration)));

        Assert.Equal(e.Start.AddMinutes(minutes), e.End);
    }

    [Fact]
    public void A_Status_Of_Called_Off_Is_Kept()
    {
        var file = ICalCodec.Parse(Ics(Event("UID:1", "DTSTART:20261120T090000Z", "STATUS:CANCELLED"), "CANCEL"))!;

        Assert.True(file.Events[0].Cancelled);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a calendar")]
    [InlineData("BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n")]
    [InlineData("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nSUMMARY:no uid\r\nDTSTART:20261120T090000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")]
    [InlineData("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:1\r\nSUMMARY:no start\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")]
    [InlineData("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:1\r\nDTSTART:soon\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")]
    public void What_Is_Not_An_Event_Is_Not_Read(string text)
    {
        Assert.Null(ICalCodec.Parse(text));
    }

    [Fact]
    public void A_Text_That_Is_Too_Big_Is_Not_Read()
    {
        var text = Ics(Event("UID:1", "DTSTART:20261120T090000Z", "DESCRIPTION:" + new string('x', ICalCodec.MaxTextLength)));

        Assert.Null(ICalCodec.Parse(text));
    }

    [Fact]
    public void Long_Texts_Are_Cut_And_Folded_Lines_Are_Joined()
    {
        var e = One(Ics(Event("UID:1", "DTSTART:20261120T090000Z", "SUMMARY:First part of the t", " itle goes on", "\tand on")));

        Assert.Equal("First part of the title goes onand on", e.Summary);
    }

    [Fact]
    public void Alarms_And_Attachments_Are_Never_Read_As_The_Event()
    {
        var e = One(Ics(Event(
            "UID:1",
            "DTSTART:20261120T090000Z",
            "SUMMARY:Real",
            "ATTACH:http://evil.example/x",
            "BEGIN:VALARM",
            "ACTION:DISPLAY",
            "SUMMARY:Alarm title",
            "DESCRIPTION:Alarm text",
            "TRIGGER:-PT15M",
            "END:VALARM")));

        Assert.Equal("Real", e.Summary);
        Assert.Equal(string.Empty, e.Description);
    }

    [Fact]
    public void An_Address_That_Is_No_Address_Is_Not_Kept()
    {
        var e = One(Ics(Event("UID:1", "DTSTART:20261120T090000Z", "ORGANIZER:https://example.org/me", "ATTENDEE:mailto:a b@x")));

        Assert.Equal(string.Empty, e.Organizer!.Address);
        Assert.Equal(string.Empty, e.Attendees[0].Address);
    }

    // ----- repeats -----

    private static List<string> Times(string rule, string start, string from, string to, string? zone = null, params string[] more)
    {
        var lines = new List<string> { "UID:1", zone is null ? "DTSTART:" + start : "DTSTART;TZID=" + zone + ":" + start, "DTEND:" + start, "RRULE:" + rule };
        lines.AddRange(more);
        var file = ICalCodec.Parse(Ics(Event([.. lines])))!;
        return [.. ICalCodec.Expand(file.Events, Utc(from), Utc(to)).Select(o => o.Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture))];
    }

    [Fact]
    public void Daily_With_An_Interval()
    {
        var times = Times("FREQ=DAILY;INTERVAL=2", "20261101T080000Z", "2026-11-01T00:00:00", "2026-11-08T00:00:00");

        Assert.Equal(["2026-11-01T08:00", "2026-11-03T08:00", "2026-11-05T08:00", "2026-11-07T08:00"], times);
    }

    [Fact]
    public void Weekly_On_Given_Days_With_A_Count()
    {
        // Monday 2026-11-02; Monday and Wednesday, five times in all.
        var times = Times("FREQ=WEEKLY;BYDAY=MO,WE;COUNT=5", "20261102T080000Z", "2026-11-01T00:00:00", "2026-12-31T00:00:00");

        Assert.Equal(["2026-11-02T08:00", "2026-11-04T08:00", "2026-11-09T08:00", "2026-11-11T08:00", "2026-11-16T08:00"], times);
    }

    [Fact]
    public void Weekly_Counts_The_Weeks_From_The_Start()
    {
        var times = Times("FREQ=WEEKLY;INTERVAL=2;BYDAY=FR", "20261106T080000Z", "2026-11-01T00:00:00", "2026-12-15T00:00:00");

        Assert.Equal(["2026-11-06T08:00", "2026-11-20T08:00", "2026-12-04T08:00"], times);
    }

    [Fact]
    public void A_Series_Ends_At_Its_Until_Date()
    {
        var times = Times("FREQ=DAILY;UNTIL=20261103T080000Z", "20261101T080000Z", "2026-11-01T00:00:00", "2026-11-30T00:00:00");

        Assert.Equal(["2026-11-01T08:00", "2026-11-02T08:00", "2026-11-03T08:00"], times);
    }

    [Fact]
    public void An_Until_Date_Includes_The_Whole_Day()
    {
        var times = Times("FREQ=DAILY;UNTIL=20261102", "20261101T080000Z", "2026-11-01T00:00:00", "2026-11-30T00:00:00");

        Assert.Equal(["2026-11-01T08:00", "2026-11-02T08:00"], times);
    }

    [Fact]
    public void Left_Out_Dates_Are_Skipped_But_Still_Count()
    {
        var times = Times("FREQ=DAILY;COUNT=4", "20261101T080000Z", "2026-11-01T00:00:00", "2026-11-30T00:00:00", null, "EXDATE:20261102T080000Z");

        Assert.Equal(["2026-11-01T08:00", "2026-11-03T08:00", "2026-11-04T08:00"], times);
    }

    [Fact]
    public void Monthly_On_The_Second_Tuesday_And_On_The_Last_Day()
    {
        var second = Times("FREQ=MONTHLY;BYDAY=2TU", "20261110T080000Z", "2026-11-01T00:00:00", "2027-02-01T00:00:00");
        var last = Times("FREQ=MONTHLY;BYMONTHDAY=-1", "20261130T080000Z", "2026-11-01T00:00:00", "2027-02-28T00:00:00");

        Assert.Equal(["2026-11-10T08:00", "2026-12-08T08:00", "2027-01-12T08:00"], second);
        Assert.Equal(["2026-11-30T08:00", "2026-12-31T08:00", "2027-01-31T08:00"], last);
    }

    [Fact]
    public void Monthly_On_The_Thirty_First_Skips_Short_Months()
    {
        var times = Times("FREQ=MONTHLY", "20260131T080000Z", "2026-01-01T00:00:00", "2026-06-01T00:00:00");

        Assert.Equal(["2026-01-31T08:00", "2026-03-31T08:00", "2026-05-31T08:00"], times);
    }

    [Fact]
    public void Yearly_On_The_Day_Of_The_Start_And_In_A_Chosen_Month()
    {
        var plain = Times("FREQ=YEARLY", "20260315T080000Z", "2026-01-01T00:00:00", "2029-01-01T00:00:00");
        var months = Times("FREQ=YEARLY;BYMONTH=3,9;BYMONTHDAY=1", "20260301T080000Z", "2026-01-01T00:00:00", "2027-12-31T00:00:00");

        Assert.Equal(["2026-03-15T08:00", "2027-03-15T08:00", "2028-03-15T08:00"], plain);
        Assert.Equal(["2026-03-01T08:00", "2026-09-01T08:00", "2027-03-01T08:00", "2027-09-01T08:00"], months);
    }

    [Fact]
    public void A_Series_Keeps_Its_Hour_Through_The_Change_Of_Summer_Time()
    {
        // Monday 10:00 in Berlin: 08:00 UTC in summer, 09:00 UTC after the clocks go back on 2026-10-25.
        var times = Times("FREQ=WEEKLY", "20261019T100000", "2026-10-19T00:00:00", "2026-11-03T00:00:00", "Europe/Berlin");

        Assert.Equal(["2026-10-19T08:00", "2026-10-26T09:00", "2026-11-02T09:00"], times);
    }

    [Fact]
    public void Only_The_Range_Asked_For_Is_Returned()
    {
        var times = Times("FREQ=DAILY", "20200101T080000Z", "2026-11-10T00:00:00", "2026-11-12T00:00:00");

        Assert.Equal(["2026-11-10T08:00", "2026-11-11T08:00"], times);
    }

    [Fact]
    public void A_Rule_Outside_The_Understood_Part_Shows_The_Event_Once()
    {
        var file = ICalCodec.Parse(Ics(Event("UID:1", "DTSTART:20261102T080000Z", "DTEND:20261102T090000Z", "RRULE:FREQ=MONTHLY;BYDAY=MO,TU;BYSETPOS=-1")))!;
        var e = file.Events[0];

        Assert.True(e.RepeatsUnsupported);
        Assert.Null(e.Recurrence);
        Assert.Equal("FREQ=MONTHLY;BYDAY=MO,TU;BYSETPOS=-1", e.RuleText);
        Assert.Single(ICalCodec.Expand(file.Events, Utc("2026-01-01T00:00:00"), Utc("2028-01-01T00:00:00")));
    }

    [Theory]
    [InlineData("FREQ=HOURLY")]
    [InlineData("FREQ=DAILY;BYHOUR=9")]
    [InlineData("FREQ=DAILY;COUNT=2;UNTIL=20261201")]
    [InlineData("FREQ=WEEKLY;BYDAY=1MO")]
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=DAILY;INTERVAL=5000")]
    [InlineData("COUNT=3")]
    [InlineData("FREQ=YEARLY;BYDAY=1MO")]
    [InlineData("FREQ=DAILY;X-THING=1")]
    [InlineData("nonsense")]
    public void Rules_That_Are_Not_Guessed_At(string rule)
    {
        Assert.Null(ICalCodec.ParseRule(rule));
    }

    [Fact]
    public void A_Changed_Occurrence_Replaces_The_One_It_Is_For_And_A_Called_Off_One_Is_Dropped()
    {
        var text = Ics(
            Event("UID:s", "DTSTART:20261101T080000Z", "DTEND:20261101T090000Z", "SUMMARY:Standup", "RRULE:FREQ=DAILY;COUNT=4")
            + Event("UID:s", "RECURRENCE-ID:20261102T080000Z", "DTSTART:20261102T110000Z", "DTEND:20261102T120000Z", "SUMMARY:Standup (moved)")
            + Event("UID:s", "RECURRENCE-ID:20261103T080000Z", "DTSTART:20261103T080000Z", "DTEND:20261103T090000Z", "STATUS:CANCELLED"));

        var times = ICalCodec.Expand(ICalCodec.Parse(text)!.Events, Utc("2026-11-01T00:00:00"), Utc("2026-11-30T00:00:00"));

        Assert.Equal(
            ["2026-11-01T08:00 Standup", "2026-11-02T11:00 Standup (moved)", "2026-11-04T08:00 Standup"],
            times.Select(o => o.Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture) + " " + o.Event.Summary));
    }

    [Fact]
    public void A_Called_Off_Event_Does_Not_Happen()
    {
        var file = ICalCodec.Parse(Ics(Event("UID:1", "DTSTART:20261120T090000Z", "STATUS:CANCELLED")))!;

        Assert.Empty(ICalCodec.Expand(file.Events, Utc("2026-11-01T00:00:00"), Utc("2026-12-01T00:00:00")));
    }

    [Fact]
    public void An_Event_Overlapping_The_Range_Is_In_It_Even_If_It_Started_Before()
    {
        var file = ICalCodec.Parse(Ics(Event("UID:1", "DTSTART:20261119T220000Z", "DTEND:20261120T020000Z")))!;

        Assert.Single(ICalCodec.Expand(file.Events, Utc("2026-11-20T00:00:00"), Utc("2026-11-21T00:00:00")));
        Assert.Empty(ICalCodec.Expand(file.Events, Utc("2026-11-20T02:00:00"), Utc("2026-11-21T00:00:00")));
    }

    [Fact]
    public void The_Number_Of_Times_Returned_Is_Bounded()
    {
        var file = ICalCodec.Parse(Ics(Event("UID:1", "DTSTART:20200101T080000Z", "DTEND:20200101T090000Z", "RRULE:FREQ=DAILY")))!;

        var all = ICalCodec.Expand(file.Events, Utc("2020-01-01T00:00:00"), Utc("2030-01-01T00:00:00"), max: 50);

        Assert.Equal(50, all.Count);
    }

    // ----- writing -----

    private static CalendarEventInput Input(string repeat = "none", bool allDay = false, string? zone = null, string summary = "Dentist", string description = "", string location = "") =>
        new(summary, description, location, Utc("2026-11-20T09:00:00"), Utc("2026-11-20T10:00:00"), allDay, zone, repeat);

    [Fact]
    public void An_Event_Written_Is_Read_Back_The_Same()
    {
        var text = ICalCodec.Write("uid-9", Input(description: "Bring the card\nand the X-ray", location: "Main St 1, 2nd floor"), now: Utc("2026-11-01T12:00:00"));
        var e = One(text);

        Assert.Equal("uid-9", e.Uid);
        Assert.Equal("Dentist", e.Summary);
        Assert.Equal("Bring the card\nand the X-ray", e.Description);
        Assert.Equal("Main St 1, 2nd floor", e.Location);
        Assert.Equal(Utc("2026-11-20T09:00:00"), e.Start);
        Assert.Equal(Utc("2026-11-20T10:00:00"), e.End);
        Assert.Contains("PRODID:-//Vinette//Calendar//EN", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Whole_Day_Event_Is_Written_As_Dates()
    {
        var input = new CalendarEventInput("Holiday", string.Empty, string.Empty, Utc("2026-12-24T00:00:00"), Utc("2026-12-26T00:00:00"), true, null, "none");

        var text = ICalCodec.Write("u", input);

        Assert.Contains("DTSTART;VALUE=DATE:20261224", text, StringComparison.Ordinal);
        Assert.Contains("DTEND;VALUE=DATE:20261226", text, StringComparison.Ordinal);
        var e = One(text);
        Assert.True(e.AllDay);
        Assert.Equal(Utc("2026-12-26T00:00:00"), e.End);
    }

    [Fact]
    public void A_Series_Is_Written_In_Its_Zone_And_Keeps_Its_Hour()
    {
        var input = Input("weekly", zone: "Europe/Berlin") with { Start = Utc("2026-10-19T08:00:00"), End = Utc("2026-10-19T09:00:00") };

        var text = ICalCodec.Write("u", input);
        var times = ICalCodec.Expand(ICalCodec.Parse(text)!.Events, Utc("2026-10-19T00:00:00"), Utc("2026-11-03T00:00:00"));

        Assert.Contains("DTSTART;TZID=Europe/Berlin:20261019T100000", text, StringComparison.Ordinal);
        Assert.Contains("RRULE:FREQ=WEEKLY", text, StringComparison.Ordinal);
        Assert.Equal(["2026-10-19T08:00", "2026-10-26T09:00", "2026-11-02T09:00"], times.Select(o => o.Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void A_Line_Break_In_A_Text_Cannot_Start_Another_Property()
    {
        var evil = "x\r\nATTENDEE:mailto:evil@example.org\r\nORGANIZER:mailto:evil@example.org";

        var e = One(ICalCodec.Write("u", Input(summary: evil, description: evil, location: evil)));

        Assert.Empty(e.Attendees);
        Assert.Null(e.Organizer);
        Assert.Contains("ATTENDEE:mailto:evil@example.org", e.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Written_Lines_Are_Folded_At_75_Octets_Without_Cutting_A_Letter()
    {
        var text = ICalCodec.Write("u", Input(summary: string.Concat(Enumerable.Repeat("Встреча с врачом ", 12))));

        foreach (var line in text.Split("\r\n"))
        {
            Assert.True(Encoding.UTF8.GetByteCount(line) <= 75, line);
        }

        Assert.Equal(string.Concat(Enumerable.Repeat("Встреча с врачом ", 12)).Trim(), One(text).Summary);
    }

    private const string Stored =
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Other//EN\r\nBEGIN:VEVENT\r\nUID:keep-1\r\nSEQUENCE:4\r\nSUMMARY:Old title\r\nDESCRIPTION:Old text\r\n"
        + "DTSTART:20261120T090000Z\r\nDTEND:20261120T100000Z\r\nRRULE:FREQ=WEEKLY;BYDAY=FR\r\nEXDATE:20261127T090000Z\r\nCATEGORIES:Health\r\n"
        + "ATTENDEE;PARTSTAT=ACCEPTED:mailto:friend@example.org\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:Alarm text\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT\r\n"
        + "BEGIN:VEVENT\r\nUID:keep-1\r\nRECURRENCE-ID:20261204T090000Z\r\nDTSTART:20261204T100000Z\r\nDTEND:20261204T110000Z\r\nSUMMARY:Moved\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    [Fact]
    public void A_Change_Replaces_Its_Own_Properties_And_Keeps_The_Rest()
    {
        var text = ICalCodec.Write("keep-1", Input("keep", summary: "New title", description: "New text"), Stored);

        Assert.Contains("SUMMARY:New title", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Old title", text, StringComparison.Ordinal);
        Assert.Contains("SEQUENCE:5", text, StringComparison.Ordinal);
        Assert.Contains("CATEGORIES:Health", text, StringComparison.Ordinal);
        Assert.Contains("ATTENDEE;PARTSTAT=ACCEPTED:mailto:friend@example.org", text, StringComparison.Ordinal);
        Assert.Contains("DESCRIPTION:Alarm text", text, StringComparison.Ordinal); // the alarm's own text, untouched
        Assert.Contains("TRIGGER:-PT15M", text, StringComparison.Ordinal);
        Assert.Contains("RRULE:FREQ=WEEKLY;BYDAY=FR", text, StringComparison.Ordinal);
        Assert.Contains("EXDATE:20261127T090000Z", text, StringComparison.Ordinal);
        Assert.Contains("RECURRENCE-ID:20261204T090000Z", text, StringComparison.Ordinal);
        Assert.Equal(1, Count(text, "SUMMARY:New title"));
        Assert.Equal(1, Count(text, "UID:keep-1") - 1); // the master; the changed occurrence has its own
    }

    [Fact]
    public void Making_A_Series_Single_Drops_The_Left_Out_Dates_And_The_Changed_Occurrences()
    {
        var text = ICalCodec.Write("keep-1", Input("none"), Stored);

        Assert.DoesNotContain("RRULE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("EXDATE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("RECURRENCE-ID", text, StringComparison.Ordinal);
        Assert.Single(ICalCodec.Parse(text)!.Events);
    }

    [Fact]
    public void Changing_What_Is_No_Event_Writes_A_New_One()
    {
        var text = ICalCodec.Write("u", Input(), "garbage");

        Assert.Equal("u", One(text).Uid);
    }

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    // ----- answering an invitation -----

    private static CalendarEvent Invitation(string method = "REQUEST", params string[] more) =>
        One(Ics(Event(
            [
                "UID:meet-1",
                "SEQUENCE:3",
                "SUMMARY:Kick-off",
                "DTSTART:20261120T090000Z",
                "DTEND:20261120T100000Z",
                "RRULE:FREQ=WEEKLY;COUNT=3",
                "ORGANIZER;CN=Olga:mailto:olga@example.org",
                "ATTENDEE;CN=Me;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:me@example.org",
                "ATTENDEE:mailto:other@example.org",
                .. more,
            ]), method));

    [Fact]
    public void A_Reply_Names_The_Event_The_Organizer_And_Only_The_Answer_Of_The_One_Who_Answers()
    {
        var reply = ICalCodec.WriteReply(Invitation(), "me@example.org", "Me \"Quoted\"", "ACCEPTED", Utc("2026-11-01T12:00:00"));
        var file = ICalCodec.Parse(reply)!;
        var e = file.Events.Single();

        Assert.Equal("REPLY", file.Method);
        Assert.Equal("meet-1", e.Uid);
        Assert.Equal(3, e.Sequence);
        Assert.Equal("olga@example.org", e.Organizer!.Address);
        var me = Assert.Single(e.Attendees);
        Assert.Equal("me@example.org", me.Address);
        Assert.Equal("ACCEPTED", me.PartStat);
        Assert.Equal("Me Quoted", me.Name);
    }

    [Fact]
    public void A_Name_Cannot_Break_Out_Of_Its_Parameter()
    {
        var reply = ICalCodec.WriteReply(Invitation(), "me@example.org", "X\";PARTSTAT=DECLINED:mailto:evil@example.org\r\nATTENDEE:mailto:evil@example.org", "ACCEPTED");

        var e = ICalCodec.Parse(reply)!.Events.Single();

        Assert.Equal("me@example.org", Assert.Single(e.Attendees).Address);
        Assert.Equal("ACCEPTED", e.Attendees[0].PartStat);
    }

    [Fact]
    public void An_Accepted_Invitation_Goes_Into_The_Calendar_With_The_Answer_And_Without_A_Method()
    {
        var text = ICalCodec.WriteInvited(Invitation(), "me@example.org", "TENTATIVE", Utc("2026-11-01T12:00:00"));
        var file = ICalCodec.Parse(text)!;
        var e = file.Events.Single();

        Assert.Null(file.Method);
        Assert.Equal("FREQ=WEEKLY;COUNT=3", e.RuleText);
        Assert.Equal(3, e.Sequence);
        Assert.Equal("olga@example.org", e.Organizer!.Address);
        Assert.Equal("TENTATIVE", e.Attendees.Single(a => a.Address == "me@example.org").PartStat);
        Assert.Equal("NEEDS-ACTION", e.Attendees.Single(a => a.Address == "other@example.org").PartStat);
    }

    [Fact]
    public void An_Invited_Address_That_Is_Not_In_The_List_Is_Added_On_Acceptance()
    {
        var text = ICalCodec.WriteInvited(Invitation(), "alias@example.org", "ACCEPTED");

        Assert.Contains(ICalCodec.Parse(text)!.Events[0].Attendees, a => a.Address == "alias@example.org" && a.PartStat == "ACCEPTED");
    }

    // ----- input -----

    [Theory]
    [InlineData("", "none", false)]
    [InlineData("Title", "none", true)]
    [InlineData("Title", "hourly", false)]
    [InlineData("Title", "keep", true)]
    public void The_Input_Needs_A_Title_And_A_Known_Repeat(string title, string repeat, bool valid)
    {
        Assert.Equal(valid, Input(repeat, summary: title).IsValid(out _));
    }

    [Fact]
    public void The_Input_Cannot_End_Before_It_Starts_Or_Last_Over_A_Year_Or_Name_An_Unknown_Zone()
    {
        Assert.False((Input() with { End = Utc("2026-11-20T08:00:00") }).IsValid(out _));
        Assert.False((Input() with { End = Utc("2028-01-01T00:00:00") }).IsValid(out _));
        Assert.False(Input(zone: "Nowhere/Land").IsValid(out _));
        Assert.True(Input(zone: "Europe/Berlin").IsValid(out _));
    }
}
