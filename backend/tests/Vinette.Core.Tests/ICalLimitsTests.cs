using System.Globalization;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>What the reader of calendar texts takes and where it stops (VIN-317): the exact bounds, what wins when a property is written twice, and odd forms.</summary>
public sealed class ICalLimitsTests
{
    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\r\n"));

    private static string Ics(params string[] lines) => Lines(["BEGIN:VCALENDAR", .. lines, "END:VCALENDAR"]);

    private static string[] Event(params string[] lines) => ["BEGIN:VEVENT", "UID:1", "DTSTART:20261120T090000Z", .. lines, "END:VEVENT"];

    private static CalendarEvent One(params string[] lines) => ICalCodec.Parse(Ics(Event(lines)))!.Events.Single();

    [Fact]
    public void A_Text_Of_The_Largest_Size_Is_Read()
    {
        var head = Ics(Event("DESCRIPTION:"));
        var text = head.Replace("DESCRIPTION:", "DESCRIPTION:" + new string('x', ICalCodec.MaxTextLength - head.Length), StringComparison.Ordinal);

        Assert.Equal(ICalCodec.MaxTextLength, text.Length);
        Assert.Equal(CalendarEventInput.MaxDescription, ICalCodec.Parse(text)!.Events.Single().Description.Length);
    }

    [Fact]
    public void Events_And_Guests_Beyond_The_Limits_Are_Left_Out()
    {
        var events = Enumerable.Range(0, ICalCodec.MaxEvents + 1).SelectMany(i => Event("SUMMARY:" + i)).ToArray();
        var guests = Enumerable.Range(0, ICalCodec.MaxAttendees + 1).Select(i => $"ATTENDEE:mailto:g{i}@example.org").ToArray();

        Assert.Equal(ICalCodec.MaxEvents, ICalCodec.Parse(Ics(events))!.Events.Count);
        Assert.Equal(ICalCodec.MaxAttendees, One(guests).Attendees.Count);
    }

    [Fact]
    public void Only_The_First_Twenty_Alarms_And_Lines_Of_An_Alarm_Count()
    {
        string[] mail = ["BEGIN:VALARM", "ACTION:EMAIL", "TRIGGER:-PT1M", "END:VALARM"];
        string[] plain = ["BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER:-PT5M", "END:VALARM"];
        var filler = Enumerable.Range(0, 18).Select(i => "X-N:" + i).ToArray();

        Assert.Null(One([.. Enumerable.Repeat(mail, 20).SelectMany(a => a), .. plain]).ReminderMinutes);
        Assert.Equal(5, One([.. Enumerable.Repeat(mail, 19).SelectMany(a => a), .. plain]).ReminderMinutes);
        Assert.Equal(5, One(["BEGIN:VALARM", "ACTION:DISPLAY", .. filler, "TRIGGER:-PT5M", "END:VALARM"]).ReminderMinutes);
        Assert.Null(One(["BEGIN:VALARM", "ACTION:DISPLAY", .. filler, "X-N:19", "TRIGGER:-PT5M", "END:VALARM"]).ReminderMinutes);
    }

    [Fact]
    public void A_Method_Or_Identity_That_Is_Too_Long_Is_Not_Taken()
    {
        Assert.Equal(new string('M', 20), ICalCodec.Parse(Ics(["METHOD:" + new string('m', 20), .. Event()]))!.Method);
        Assert.Null(ICalCodec.Parse(Ics(["METHOD:" + new string('m', 21), .. Event()]))!.Method);
        Assert.NotNull(ICalCodec.Parse(Ics("BEGIN:VEVENT", "UID:" + new string('u', 500), "DTSTART:20261120T090000Z", "END:VEVENT")));
        Assert.Null(ICalCodec.Parse(Ics("BEGIN:VEVENT", "UID:" + new string('u', 501), "DTSTART:20261120T090000Z", "END:VEVENT")));
    }

    [Fact]
    public void The_First_Of_A_Property_Written_Twice_Wins()
    {
        var file = ICalCodec.Parse(Ics(
            "METHOD:REQUEST", "METHOD:CANCEL",
            "BEGIN:VEVENT", "UID:first", "UID:second", "DTSTART:20261120T090000Z", "DTSTART:20270101T090000Z", "DTEND:20261120T100000Z", "DTEND:20261120T230000Z",
            "RRULE:FREQ=DAILY", "RRULE:FREQ=WEEKLY", "RECURRENCE-ID:20261120T090000Z", "RECURRENCE-ID:20270101T090000Z",
            "ORGANIZER:mailto:a@example.org", "ORGANIZER:mailto:b@example.org", "END:VEVENT"))!;

        var e = file.Events.Single();
        Assert.Equal("REQUEST", file.Method);
        Assert.Equal("first", e.Uid);
        Assert.Equal(Utc("2026-11-20T09:00:00"), e.Start);
        Assert.Equal(Utc("2026-11-20T10:00:00"), e.End);
        Assert.Equal("DAILY", e.Recurrence!.Frequency);
        Assert.False(e.RepeatsUnsupported);
        Assert.Equal(Utc("2026-11-20T09:00:00"), e.RecurrenceId);
        Assert.Equal("a@example.org", e.Organizer!.Address);
        Assert.Equal(TimeSpan.FromHours(1), One("DURATION:PT1H", "DURATION:PT2H").End - Utc("2026-11-20T09:00:00"));
    }

    [Fact]
    public void What_Stands_Outside_The_Events_Of_The_First_Calendar_Is_Not_Read()
    {
        var text = Lines("BEGIN:VCALENDAR",
            "BEGIN:VTIMEZONE", "BEGIN:STANDARD", "DTSTART:19701025T030000", "END:STANDARD", "END:VTIMEZONE",
            "BEGIN:VTODO", "UID:todo", "DTSTART:20261120T090000Z", "BEGIN:VALARM", "ACTION:DISPLAY", "END:VALARM", "END:VTODO",
            "BEGIN:VEVENT", "UID:1", "DTSTART:20261120T090000Z", "END:VEVENT", "END:VCALENDAR",
            "BEGIN:VCALENDAR", "BEGIN:VEVENT", "UID:2", "DTSTART:20261120T090000Z", "END:VEVENT", "END:VCALENDAR");

        Assert.Equal("1", ICalCodec.Parse(text)!.Events.Single().Uid);
    }

    [Theory]
    [InlineData("STATUS:tentative", "TENTATIVE")]
    [InlineData("STATUS: CONFIRMED ", "CONFIRMED")]
    [InlineData("STATUS:MAYBE", "CONFIRMED")]
    public void Only_A_Known_Status_Is_Taken(string line, string status) => Assert.Equal(status, One(line).Status);

    [Theory]
    [InlineData("DTEND:20261120T080000Z", 0)] // an end before the start says nothing
    [InlineData("DURATION:-PT1H", 0)]
    [InlineData("DURATION:+PT1H", 60)]
    [InlineData("DURATION:P1DT2H3M4S", 1563.0667)]
    [InlineData("DURATION:P100000D", 144_000_000)]
    [InlineData("DURATION:P100001D", 0)]
    [InlineData("DURATION:P1H", 0)]
    [InlineData("DURATION:PT1D", 0)]
    [InlineData("DURATION:PT1X", 0)]
    [InlineData("DURATION:PTH", 0)]
    [InlineData("DURATION:PT1H5", 0)]
    [InlineData("DURATION:1H", 0)]
    public void An_End_Is_Taken_Only_From_A_Sound_Length(string line, double minutes)
    {
        var e = One(line);

        Assert.Equal(minutes, (e.End - e.Start).TotalMinutes, 3);
        Assert.False(e.AllDay);
    }

    [Fact]
    public void A_Date_Is_A_Whole_Day_With_Or_Without_Saying_So()
    {
        var bare = ICalCodec.Parse(Ics("BEGIN:VEVENT", "UID:1", "DTSTART:20261224", "DTEND:20261224", "END:VEVENT"))!.Events.Single();
        var said = ICalCodec.Parse(Ics("BEGIN:VEVENT", "UID:1", "DTSTART;VALUE=DATE:20261224T1", "END:VEVENT"));

        Assert.True(bare.AllDay);
        Assert.Equal(Utc("2026-12-25T00:00:00"), bare.End);
        Assert.Null(said);
    }

    [Fact]
    public void Left_Out_Times_Are_A_List_And_Are_Bounded()
    {
        var two = One("EXDATE: 20261121T090000Z, 20261122T090000Z ,");
        var many = One("EXDATE:" + string.Join(',', Enumerable.Repeat("20261121T090000Z", 1001)));

        Assert.Equal([Utc("2026-11-21T09:00:00"), Utc("2026-11-22T09:00:00")], two.ExceptionDates);
        Assert.Equal(1000, many.ExceptionDates.Count);
    }

    [Theory]
    [InlineData("-PT40320M", 40320)]
    [InlineData("-PT40321M", null)]
    public void A_Reminder_Is_At_Most_Four_Weeks(string trigger, int? minutes) =>
        Assert.Equal(minutes, One("BEGIN:VALARM", "ACTION:AUDIO", "TRIGGER:" + trigger, "END:VALARM").ReminderMinutes);

    [Theory]
    [InlineData(15, "ACTION:DISPLAY", "TRIGGER;VALUE=DURATION;RELATED=START:-PT15M")]
    [InlineData(null, "TRIGGER:-PT15M", "X-N:no action")]
    [InlineData(null, "ACTION:DISPLAY", "X-N:no trigger")]
    [InlineData(null, "ACTION:DISPLAY", "TRIGGER:-PT15M", "TRIGGER:-PT5M")]
    public void An_Alarm_Is_A_Reminder_Only_With_One_Trigger_Before_The_Start(int? minutes, params string[] alarm) =>
        Assert.Equal(minutes, One(["BEGIN:VALARM", .. alarm, "END:VALARM"]).ReminderMinutes);

    [Fact]
    public void The_Name_And_Address_Of_A_Person_Are_Bounded_And_Clean()
    {
        var longest = new string('a', 308) + "@example.org";
        var e = One(
            "ORGANIZER;CN=" + new string('n', 201) + ":MAILTO: " + longest,
            "ATTENDEE:mailto:a" + longest,
            "ATTENDEE;CN=bad\u0001name:mailto:bad\u0001@example.org",
            "ATTENDEE:mailto:nobody",
            "ATTENDEE;PARTSTAT= declined :mailto:x@example.org",
            "ATTENDEE;PARTSTAT=LATER:mailto:y@example.org");

        Assert.Equal(longest, e.Organizer!.Address);
        Assert.Equal(200, e.Organizer.Name.Length);
        Assert.Equal(string.Empty, e.Attendees[0].Address);
        Assert.Equal(new CalendarPerson(string.Empty, string.Empty, "NEEDS-ACTION"), e.Attendees[1]);
        Assert.Equal(string.Empty, e.Attendees[2].Address);
        Assert.Equal("DECLINED", e.Attendees[3].PartStat);
        Assert.Equal("NEEDS-ACTION", e.Attendees[4].PartStat);
    }

    // ----- lines -----

    [Fact]
    public void Odd_Lines_Are_Joined_Or_Skipped()
    {
        var text = " BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\n:no name\r\nno colon\r\nUID:1\rDTSTART;=x;VALUE:20261120T090000Z\nitem1.SUMMARY:ab\r\n\r\n\r\n cd\\\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

        var e = ICalCodec.Parse(text)!.Events.Single();

        Assert.Equal("abcd\\", e.Summary);
        Assert.Equal(Utc("2026-11-20T09:00:00"), e.Start);
    }

    [Fact]
    public void A_Quoted_Parameter_May_Hold_Colons_And_Semicolons()
    {
        var e = One("ORGANIZER;CN=\"a:b;c=d\":mailto:a@example.org");

        Assert.Equal(new CalendarPerson("a@example.org", "a:b;c=d", null), e.Organizer);
    }

    [Fact]
    public void A_Text_Is_Kept_Up_To_Its_Limit()
    {
        var full = new string('s', CalendarEventInput.MaxSummary);

        Assert.Equal(full, One("SUMMARY:" + full).Summary);
        Assert.Equal(full, One("SUMMARY:" + full + "tail").Summary);
    }

    [Fact]
    public void Lines_Beyond_The_Limit_Are_Not_Read()
    {
        var filler = Enumerable.Repeat("X-N:1", 20_000).ToArray();

        Assert.Null(ICalCodec.Parse(Ics([.. filler, .. Event()])));
    }

    [Fact]
    public void A_Line_Of_Exactly_75_Octets_Is_Not_Folded()
    {
        var input = new CalendarEventInput(new string('a', 75 - "SUMMARY:".Length), string.Empty, string.Empty, Utc("2026-11-20T09:00:00"), Utc("2026-11-20T10:00:00"), false, null, "none");

        Assert.Contains("\r\n" + "SUMMARY:" + input.Summary + "\r\n", ICalCodec.Write("u", input), StringComparison.Ordinal);
    }

    // ----- zones -----

    [Theory]
    [InlineData("/UTC", true)]
    [InlineData("/citadel.org/Europe/Berlin", true)]
    [InlineData("/Europe/Berlin", true)]
    [InlineData("/a\u0001/Europe/Berlin", false)]
    [InlineData("UTC/Europe/Berlin", false)]
    public void A_Zone_Is_Found_By_The_Name_At_The_End_Of_A_Path(string id, bool found) => Assert.Equal(found, ICalCodec.FindZone(id) is not null);

    [Fact]
    public void A_Very_Long_Path_Is_Not_A_Zone_Even_With_A_Zone_At_Its_End()
    {
        Assert.NotNull(ICalCodec.FindZone("/" + new string('a', 85) + "/Europe/Berlin")); // 100 characters
        Assert.Null(ICalCodec.FindZone("/" + new string('a', 86) + "/Europe/Berlin"));
    }

    // ----- what the user writes -----

    private static CalendarEventInput Input() =>
        new("t", string.Empty, string.Empty, Utc("2026-11-20T09:00:00"), Utc("2026-11-20T10:00:00"), false, null, "none");

    [Fact]
    public void The_Input_Is_Valid_Up_To_Every_Limit_And_No_Further()
    {
        var at = Input();

        Valid(at with { Summary = new string('s', CalendarEventInput.MaxSummary) });
        Valid(at with { Description = new string('d', CalendarEventInput.MaxDescription), Location = new string('l', CalendarEventInput.MaxLocation) });
        Valid(at with { End = at.Start });
        Valid(at with { End = at.Start.AddDays(366) });
        Valid(at with { Calendar = new string('c', 200) });
        Invalid(at with { Summary = new string('s', CalendarEventInput.MaxSummary + 1) }, "title");
        Invalid(at with { Description = new string('d', CalendarEventInput.MaxDescription + 1) }, "description");
        Invalid(at with { Location = new string('l', CalendarEventInput.MaxLocation + 1) }, "place");
        Invalid(at with { End = at.Start.AddTicks(-1) }, "before");
        Invalid(at with { End = at.Start.AddDays(366).AddTicks(1) }, "year");
        Invalid(at with { Repeat = "sometimes" }, "repeat");
        Invalid(at with { ReminderMinutes = -2 }, "reminder");
        Invalid(at with { Calendar = string.Empty }, "calendar");
        Invalid(at with { Calendar = new string('c', 201) }, "calendar");
        Invalid(at with { Calendar = "a\nb" }, "calendar");
        Invalid(at with { TimeZone = "Nowhere/Land" }, "zone");
        Invalid(at with { Attendees = ["x"] }, "guests");

        static void Valid(CalendarEventInput input)
        {
            Assert.True(input.IsValid(out var problem), problem);
            Assert.Null(problem);
        }

        static void Invalid(CalendarEventInput input, string about)
        {
            Assert.False(input.IsValid(out var problem));
            Assert.Contains(about, problem, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("a@b.c", true)]
    [InlineData("@.c", false)]
    [InlineData("a@.@", false)]
    [InlineData("a\"@b.c", false)]
    [InlineData("a.b@c", false)]
    public void A_Guest_Address_Needs_Both_Sides(string address, bool valid) => Assert.Equal(valid, CalendarEventInput.IsGuestAddress(address));

    [Fact]
    public void A_Guest_Address_Is_At_Most_254_Characters()
    {
        Assert.True(CalendarEventInput.IsGuestAddress(new string('a', 248) + "@ex.org"[..6]));
        Assert.False(CalendarEventInput.IsGuestAddress(new string('a', 250) + "@ex.org"[..6]));
    }
}
