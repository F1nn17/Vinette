using System.Globalization;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>Repeat rules at their bounds and the changes of single occurrences in texts other programs write (VIN-317).</summary>
public sealed class ICalSeriesTests
{
    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static readonly DateTimeOffset Now = Utc("2026-10-01T12:00:00");

    private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\r\n"));

    private static string Ics(params string[] lines) => Lines(["BEGIN:VCALENDAR", .. lines, "END:VCALENDAR"]);

    private static string[] Event(params string[] lines) => ["BEGIN:VEVENT", "UID:s", .. lines, "END:VEVENT"];

    // ----- rules -----

    [Theory]
    [InlineData("FREQ=DAILY;INTERVAL=1", true)]
    [InlineData("FREQ=DAILY;INTERVAL=1000", true)]
    [InlineData("FREQ=DAILY;INTERVAL=1001", false)]
    [InlineData("FREQ=DAILY;COUNT=1", true)]
    [InlineData("FREQ=DAILY;COUNT=100000", true)]
    [InlineData("FREQ=DAILY;COUNT=100001", false)]
    [InlineData("FREQ=DAILY;COUNT=0", false)]
    [InlineData("FREQ=DAILY;BYDAY=SU", true)]
    [InlineData("FREQ=DAILY;BYDAY=1SU", false)]
    [InlineData("FREQ=DAILY;BYMONTHDAY=1", false)]
    [InlineData("FREQ=WEEKLY;BYMONTHDAY=1", false)]
    [InlineData("FREQ=MONTHLY;BYDAY=+5MO,-5MO", true)]
    [InlineData("FREQ=MONTHLY;BYDAY=6MO", false)]
    [InlineData("FREQ=MONTHLY;BYDAY=-6MO", false)]
    [InlineData("FREQ=MONTHLY;BYDAY=0MO", false)]
    [InlineData("FREQ=MONTHLY;BYDAY=XMO", false)]
    [InlineData("FREQ=MONTHLY;BYDAY=M", false)]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=31,-31", true)]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=32", false)]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=-32", false)]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=0", false)]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=x", false)]
    [InlineData("FREQ=MONTHLY;BYMONTH=1,12", true)]
    [InlineData("FREQ=MONTHLY;BYMONTH=0", false)]
    [InlineData("FREQ=MONTHLY;BYMONTH=13", false)]
    [InlineData("FREQ=YEARLY;BYMONTH=1;BYDAY=1MO", true)]
    public void A_Rule_Is_Taken_Within_Its_Bounds(string rule, bool understood) => Assert.Equal(understood, ICalCodec.ParseRule(rule) is not null);

    // ----- expansion -----

    private static string[] Times(string rule, string start, string from, string to) =>
        [.. ICalCodec.Expand(ICalCodec.Parse(Ics(Event("DTSTART:" + start, "RRULE:" + rule)))!.Events, Utc(from), Utc(to))
            .Select(o => o.Start.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))];

    [Theory]
    // Daily, filtered by weekday and month.
    [InlineData("FREQ=DAILY;BYDAY=MO,TU", "20261102", "2026-11-18", "2026-11-02 2026-11-03 2026-11-09 2026-11-10 2026-11-16 2026-11-17")]
    [InlineData("FREQ=DAILY;BYMONTH=12;BYDAY=TU", "20261201", "2026-12-20", "2026-12-01 2026-12-08 2026-12-15")]
    [InlineData("FREQ=DAILY;BYMONTH=12;INTERVAL=10", "20261121", "2026-12-25", "2026-11-21 2026-12-01 2026-12-11 2026-12-21")]
    // Weekly, filtered by month.
    [InlineData("FREQ=WEEKLY;BYMONTH=12", "20261124", "2026-12-16", "2026-11-24 2026-12-01 2026-12-08 2026-12-15")]
    // Monthly and yearly with a step, and in chosen months.
    [InlineData("FREQ=MONTHLY;INTERVAL=2", "20261105", "2027-04-01", "2026-11-05 2027-01-05 2027-03-05")]
    [InlineData("FREQ=MONTHLY;BYMONTH=1,3", "20270110", "2028-02-01", "2027-01-10 2027-03-10 2028-01-10")]
    [InlineData("FREQ=YEARLY;INTERVAL=2", "20260315", "2031-01-01", "2026-03-15 2028-03-15 2030-03-15")]
    [InlineData("FREQ=YEARLY;BYMONTH=9,3", "20260310", "2028-01-01", "2026-03-10 2026-09-10 2027-03-10 2027-09-10")]
    // Days of the month and weekdays.
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=13;BYDAY=FR", "20261113", "2027-09-01", "2026-11-13 2027-08-13")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO", "20261123", "2026-12-15", "2026-11-23 2026-11-30 2026-12-07 2026-12-14")]
    [InlineData("FREQ=MONTHLY;BYDAY=1MO", "20261102", "2027-01-31", "2026-11-02 2026-12-07 2027-01-04")]
    [InlineData("FREQ=MONTHLY;BYDAY=-1FR", "20261127", "2027-01-31", "2026-11-27 2026-12-25 2027-01-29")]
    [InlineData("FREQ=MONTHLY;BYDAY=5MO", "20261130", "2027-05-01", "2026-11-30 2027-03-29")]
    [InlineData("FREQ=MONTHLY;BYDAY=-5MO", "20261102", "2027-05-01", "2026-11-02 2027-03-01")]
    // The 31st only in the months that have one, and either of two weekdays on the 13th.
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=31", "20260131", "2026-06-01", "2026-01-31 2026-03-31 2026-05-31")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=13;BYDAY=FR,SA", "20260213", "2026-12-01", "2026-02-13 2026-03-13 2026-06-13 2026-11-13")]
    public void A_Series_Happens_On_The_Days_Of_Its_Rule(string rule, string start, string to, string expected) =>
        Assert.Equal(expected.Split(' '), Times(rule, start + "T080000Z", "2026-01-01T00:00:00", to + "T00:00:00"));

    [Fact]
    public void A_Single_Event_Is_Not_Marked_As_Repeating_And_A_Changed_Occurrence_Is()
    {
        var single = ICalCodec.Parse(Ics(Event("DTSTART:20261120T100000Z")))!.Events;
        var changed = ICalCodec.Parse(Ics(Event("RECURRENCE-ID:20261120T100000Z", "DTSTART:20261120T110000Z")))!.Events;
        var from = Utc("2026-11-01T00:00:00");
        var to = Utc("2026-12-01T00:00:00");

        Assert.False(Assert.Single(ICalCodec.Expand(single, from, to)).Repeating);
        Assert.True(Assert.Single(ICalCodec.Expand(changed, from, to)).Repeating);
    }

    [Fact]
    public void A_Series_Is_Cut_When_The_Budget_Of_Steps_Runs_Out()
    {
        var events = ICalCodec.Parse(Ics(Event("DTSTART:20261101T080000Z", "RRULE:FREQ=DAILY")))!.Events;
        var budget = new ExpansionBudget(10);

        var times = ICalCodec.Expand(events, Utc("2026-11-01T00:00:00"), Utc("2026-12-01T00:00:00"), budget: budget);

        // A step for each period of the rule and one for each day in it.
        Assert.Equal(5, times.Count);
        Assert.True(budget.Exhausted);
    }

    [Fact]
    public void A_Series_Runs_To_The_Last_Year_There_Is()
    {
        Assert.Equal(["9997-06-01", "9998-06-01", "9999-06-01"], Times("FREQ=YEARLY", "99970601T080000Z", "9997-01-01T00:00:00", "9999-12-31T00:00:00"));
    }

    [Theory]
    [InlineData("FREQ=DAILY", 2)]
    [InlineData("FREQ=WEEKLY", 1)]
    [InlineData("FREQ=WEEKLY;BYDAY=MO,SU", 1)] // the week that holds days past the end is not opened
    [InlineData("FREQ=MONTHLY", 1)]
    public void A_Series_At_The_Very_End_Of_The_Calendar_Stops_Instead_Of_Failing(string rule, int times)
    {
        // A date no program should send, and one a stranger can: 9999-12-30 is a Thursday, two days before there are no more days.
        Assert.Equal(times, Times(rule, "99991230T080000Z", "9999-01-01T00:00:00", "9999-12-31T23:00:00").Length);
    }

    [Fact]
    public void A_Long_Occurrence_That_Would_End_After_The_Last_Day_Ends_With_It()
    {
        var events = ICalCodec.Parse(Ics(Event("DTSTART:99991220T080000Z", "DTEND:99991230T080000Z", "RRULE:FREQ=DAILY;COUNT=5")))!.Events;

        var times = ICalCodec.Expand(events, Utc("9999-01-01T00:00:00"), Utc("9999-12-31T23:00:00"));

        Assert.Equal(5, times.Count);
        Assert.Equal(DateTimeOffset.MaxValue, times[^1].End);
    }

    [Theory]
    [InlineData("DTSTART;TZID=America/New_York:99991231T230000")]
    [InlineData("DTSTART;TZID=Europe/Berlin:00010101T000000")]
    [InlineData("DTSTART:20261120T090000Z\r\nDURATION:P100000D\r\nEXDATE;TZID=America/New_York:99991231T230000")]
    [InlineData("DTSTART:99991231T230000Z\r\nDURATION:P1D")]
    [InlineData("DTSTART;VALUE=DATE:99991231")]
    public void A_Time_At_The_Edge_Of_The_Calendar_Is_Read_Without_A_Failure(string lines) =>
        Assert.NotNull(ICalCodec.Parse(Ics(Event(lines))));

    [Fact]
    public void A_Length_No_Calendar_Can_Hold_Is_Not_Taken()
    {
        var endless = "DURATION:P" + string.Concat(Enumerable.Repeat("100000W", 20));

        var e = ICalCodec.Parse(Ics(Event("DTSTART:20261120T090000Z", endless)))!.Events.Single();

        Assert.Equal(e.Start, e.End);
    }

    [Theory]
    [InlineData("20261120T100000Z", "20261120T100000Z", true)] // no length, at the start of the range
    [InlineData("20261120T120000Z", "20261120T120000Z", false)] // no length, at its end
    [InlineData("20261120T090000Z", "20261120T100000Z", false)] // ends as the range begins
    [InlineData("20261120T120000Z", "20261120T130000Z", false)] // begins as the range ends
    [InlineData("20261120T115900Z", "20261120T130000Z", true)]
    public void A_Range_Holds_Its_Start_And_Not_Its_End(string start, string end, bool inside)
    {
        var events = ICalCodec.Parse(Ics(Event("DTSTART:" + start, "DTEND:" + end)))!.Events;

        Assert.Equal(inside ? 1 : 0, ICalCodec.Expand(events, Utc("2026-11-20T10:00:00"), Utc("2026-11-20T12:00:00")).Count);
    }

    // ----- one occurrence -----

    // A weekly series as another program may write it: the alarm stands before some of the event's own lines.
    private static readonly string[] AlarmBlock = ["BEGIN:VALARM", "ACTION:EMAIL", "SUMMARY:Alarm mail", "DESCRIPTION:Alarm body", "TRIGGER:-PT5M", "END:VALARM"];

    private static string Series(params string[] more) => Ics(Event(
    [
        "DTSTART;TZID=Europe/Berlin:20261019T100000", "DTEND;TZID=Europe/Berlin:20261019T103000", "RRULE:FREQ=WEEKLY;COUNT=6", .. AlarmBlock,
        "SUMMARY:Standup", "LOCATION:Room 1", "DESCRIPTION:News", "CATEGORIES:Work", .. more,
    ]));

    private static readonly DateTimeOffset Oct26 = Utc("2026-10-26T09:00:00");
    private static readonly DateTimeOffset Nov02 = Utc("2026-11-02T09:00:00");

    private static CalendarEventInput Input(string summary = "Changed", bool allDay = false, DateTimeOffset? start = null, int? reminder = null, string location = "", string description = "") =>
        new(summary, description, location, start ?? Oct26, (start ?? Oct26).AddMinutes(allDay ? 0 : 30), allDay, "Europe/Berlin", "keep", reminder);

    [Fact]
    public void A_Changed_Occurrence_Is_Written_After_The_Series_With_Its_Own_Lines_And_The_Alarm_Untouched()
    {
        var text = ICalCodec.ChangeOccurrence(Series(), Oct26, Input(), Berlin, Now)!;

        Assert.EndsWith(
            Lines(
            [
                "CATEGORIES:Work", "END:VEVENT",
                "BEGIN:VEVENT", "UID:s", "DTSTAMP:20261001T120000Z", "SEQUENCE:1", "RECURRENCE-ID;TZID=Europe/Berlin:20261026T100000", "SUMMARY:Changed",
                "DTSTART;TZID=Europe/Berlin:20261026T100000", "DTEND;TZID=Europe/Berlin:20261026T103000", .. AlarmBlock, "CATEGORIES:Work", "END:VEVENT",
                "END:VCALENDAR",
            ]),
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_Second_Change_Goes_Right_After_The_Series_And_Leaves_The_First()
    {
        var one = ICalCodec.ChangeOccurrence(Series(), Oct26, Input("One", location: "Hall", description: "Longer"), Berlin)!;
        var two = ICalCodec.ChangeOccurrence(one, Nov02, Input("Two", start: Nov02), Berlin)!;

        var events = ICalCodec.Parse(two, Berlin)!.Events;

        Assert.Equal(["Standup", "Two", "One"], events.Select(e => e.Summary));
        Assert.Equal("Hall", events[2].Location);
        Assert.Equal("Longer", events[2].Description);
    }

    [Fact]
    public void A_Reminder_At_The_Start_Is_Set_On_The_Occurrence()
    {
        var text = ICalCodec.ChangeOccurrence(Series(), Oct26, Input(reminder: 0), Berlin)!;

        Assert.Equal(0, ICalCodec.Parse(text, Berlin)!.Events.Single(e => e.RecurrenceId is not null).ReminderMinutes);
    }

    [Fact]
    public void A_Whole_Day_Occurrence_Lasts_At_Least_Its_Day()
    {
        var days = Ics(Event("SUMMARY:D", "DTSTART;VALUE=DATE:20261019", "RRULE:FREQ=DAILY;COUNT=3"));
        var at = Utc("2026-10-20T00:00:00");

        var text = ICalCodec.ChangeOccurrence(days, at, Input(allDay: true, start: at), Berlin)!;

        Assert.Contains(Lines("DTSTART;VALUE=DATE:20261020", "DTEND;VALUE=DATE:20261021"), text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_First_Occurrence_And_Those_Up_To_Fifty_Years_Can_Be_Named()
    {
        var daily = Ics(Event("DTSTART:20261019T080000Z", "DTEND:20261019T090000Z", "RRULE:FREQ=DAILY"));
        var first = Utc("2026-10-19T08:00:00");

        Assert.NotNull(ICalCodec.RemoveOccurrence(daily, first, Berlin));
        Assert.NotNull(ICalCodec.RemoveOccurrence(daily, first.AddDays(366 * 50), Berlin));
        Assert.Null(ICalCodec.RemoveOccurrence(daily, first.AddDays((366 * 50) + 1), Berlin));
    }

    [Theory]
    [InlineData("Etc/GMT+3", "EXDATE;TZID=Etc/GMT+3:20261020T100000", "2026-10-20T13:00:00")]
    [InlineData("/mozilla.org/20050126_1/Europe/Berlin", "EXDATE;TZID=/mozilla.org/20050126_1/Europe/Berlin:20261020T100000", "2026-10-20T08:00:00")]
    [InlineData("\"W. Europe Standard Time\"", "EXDATE;TZID=Europe/Berlin:20261020T100000", "2026-10-20T08:00:00")]
    public void A_Left_Out_Time_Names_The_Zone_As_The_Start_Does(string zone, string line, string at)
    {
        var daily = Ics(Event("DTSTART;TZID=" + zone + ":20261019T100000", "RRULE:FREQ=DAILY;COUNT=3"));

        var text = ICalCodec.RemoveOccurrence(daily, Utc(at), Berlin)!;

        Assert.Contains("\r\n" + line + "\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Floating_Series_Stays_Floating()
    {
        var daily = Ics(Event("DTSTART:20261019T100000", "RRULE:FREQ=DAILY;COUNT=3"));

        var text = ICalCodec.RemoveOccurrence(daily, Utc("2026-10-20T08:00:00"), Berlin)!;

        Assert.Contains("\r\nEXDATE:20261020T100000\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Series_Without_A_Version_Number_Gets_One_When_A_Time_Is_Left_Out()
    {
        var text = ICalCodec.RemoveOccurrence(Ics(Event("DTSTART:20261019T080000Z", "RRULE:FREQ=DAILY;COUNT=3")), Utc("2026-10-20T08:00:00"), Berlin)!;

        Assert.Equal(1, ICalCodec.Parse(text, Berlin)!.Events.Single().Sequence);
    }

    [Theory]
    [InlineData("END:VEVENT")]
    [InlineData("BEGIN:VCALENDAR")]
    public void A_Broken_Text_Is_Not_Changed(string missing)
    {
        var broken = Series().Replace(missing + "\r\n", string.Empty, StringComparison.Ordinal);

        Assert.Null(ICalCodec.ChangeOccurrence(broken, Oct26, Input(), Berlin));
        Assert.Null(ICalCodec.RemoveOccurrence(broken, Oct26, Berlin));
        Assert.Null(ICalCodec.EndSeriesBefore(broken, Oct26, Berlin));
        Assert.Null(ICalCodec.SplitFrom(broken, Oct26, Input(), "n", Berlin));
    }

    [Fact]
    public void A_Cut_Drops_The_Left_Out_And_The_Changed_Times_From_The_Cut_On()
    {
        var series = Series("EXDATE;TZID=Europe/Berlin:20261026T100000, 20261102T100000,20261116T100000");
        var changed = ICalCodec.ChangeOccurrence(series, Utc("2026-11-09T09:00:00"), Input(start: Utc("2026-11-09T09:00:00")), Berlin)!;

        var cut = ICalCodec.EndSeriesBefore(changed, Utc("2026-11-09T09:00:00"), Berlin)!;

        Assert.Contains("\r\nEXDATE;TZID=Europe/Berlin:20261026T100000,20261102T100000\r\n", cut, StringComparison.Ordinal);
        Assert.Contains("\r\nRRULE:FREQ=WEEKLY;UNTIL=20261109T085959Z\r\n", cut, StringComparison.Ordinal);
        Assert.DoesNotContain("RECURRENCE-ID", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Split_Gives_The_New_Series_Its_Own_Identity_And_Starts_Its_Versions_Anew()
    {
        var split = ICalCodec.SplitFrom(Series("SEQUENCE:7"), Nov02, Input("Retro", start: Nov02), "s2", Berlin, Now)!;

        var made = ICalCodec.Parse(split.NewText, Berlin)!.Events.Single();
        Assert.Equal("s2", made.Uid);
        Assert.Equal(1, made.Sequence);
        Assert.Equal(8, ICalCodec.Parse(split.OldText, Berlin)!.Events.Single().Sequence);
        Assert.Contains("DTSTAMP:20261001T120000Z", split.NewText, StringComparison.Ordinal);
    }
}
