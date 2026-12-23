using System.Globalization;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>What exactly is read from a repeat rule and from the lines of an event, pinned before the readers were split (VIN-336).</summary>
public sealed class ICalRuleAndEventFieldTests
{
    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Ics(params string[] lines) =>
        string.Concat(((string[])["BEGIN:VCALENDAR", .. lines, "END:VCALENDAR"]).Select(l => l + "\r\n"));

    [Fact]
    public void Every_Part_Of_A_Rule_Is_Read()
    {
        var rule = ICalCodec.ParseRule("freq=monthly;;interval=3;until=20271231T235959z;byday=mo,-1fr;bymonthday=2,2,-1;bymonth=3,3,4;wkst=su")!;

        Assert.Equal(("MONTHLY", 3, (int?)null, false, 0), (rule.Frequency, rule.Interval, rule.Count, rule.UntilIsDate, rule.WeekStart));
        Assert.Equal(Utc("2027-12-31T23:59:59"), rule.Until);
        Assert.Equal([(1, 0), (5, -1)], rule.ByDay);
        Assert.Equal([2, -1], rule.ByMonthDay);
        Assert.Equal([3, 4], rule.ByMonth);
    }

    [Fact]
    public void A_Rule_With_Only_A_Frequency_Has_The_Defaults()
    {
        var rule = ICalCodec.ParseRule("FREQ=WEEKLY")!;

        Assert.Equal((1, (int?)null, (DateTimeOffset?)null, false, 1), (rule.Interval, rule.Count, rule.Until, rule.UntilIsDate, rule.WeekStart));
        Assert.Empty(rule.ByDay);
        Assert.Empty(rule.ByMonthDay);
        Assert.Empty(rule.ByMonth);
    }

    [Theory]
    [InlineData("")]
    [InlineData("INTERVAL=2")]
    [InlineData("FREQ")]
    [InlineData("FREQ=HOURLY")]
    [InlineData("FREQ=DAILY;FREQ=SECONDLY")]
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=DAILY;INTERVAL=-1")]
    [InlineData("FREQ=DAILY;UNTIL=tomorrow")]
    [InlineData("FREQ=DAILY;UNTIL=20271332")]
    [InlineData("FREQ=DAILY;COUNT=2;UNTIL=20271231")]
    [InlineData("FREQ=DAILY;WKST=XX")]
    [InlineData("FREQ=DAILY;BYHOUR=1")]
    [InlineData("FREQ=DAILY;BYMONTH=1,")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=1,")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO,")]
    [InlineData("FREQ=YEARLY;BYDAY=1MO")]
    public void A_Rule_Outside_The_Part_Vinette_Expands_Is_Not_Read(string rule) => Assert.Null(ICalCodec.ParseRule(rule));

    [Fact]
    public void Of_A_Part_Given_Twice_The_Last_One_Counts_And_A_Date_Once_Given_Stays_A_Date()
    {
        var rule = ICalCodec.ParseRule("FREQ=DAILY;FREQ=WEEKLY;INTERVAL=2;INTERVAL=4;UNTIL=20271231;UNTIL=20281231T100000Z")!;

        Assert.Equal(("WEEKLY", 4, true), (rule.Frequency, rule.Interval, rule.UntilIsDate));
        Assert.Equal(Utc("2028-12-31T10:00:00"), rule.Until);
    }

    [Fact]
    public void Of_A_Line_Given_Twice_Some_Count_First_And_Some_Last()
    {
        var e = ICalCodec.Parse(Ics(
            "BEGIN:VEVENT",
            "UID:first",
            "UID:second",
            "SUMMARY:one",
            "SUMMARY:two",
            "DESCRIPTION:one",
            "DESCRIPTION:two",
            "LOCATION:one",
            "LOCATION:two",
            "DTSTART:20261120T100000Z",
            "DTSTART:20261121T100000Z",
            "DTEND:20261120T110000Z",
            "DTEND:20261122T110000Z",
            "DURATION:PT5H",
            "STATUS: tentative ",
            "STATUS:unknown",
            "SEQUENCE:3",
            "SEQUENCE:x",
            "SEQUENCE:4",
            "ORGANIZER:mailto:one@example.org",
            "ORGANIZER:mailto:two@example.org",
            "RRULE:FREQ=DAILY",
            "RRULE:FREQ=WEEKLY",
            "RECURRENCE-ID:20261120T100000Z",
            "RECURRENCE-ID:20261121T100000Z",
            "EXDATE:20261122T100000Z,20261123T100000Z",
            "EXDATE:nonsense,20261124T100000Z",
            "END:VEVENT"))!.Events.Single();

        Assert.Equal(("first", "two", "two", "two"), (e.Uid, e.Summary, e.Description, e.Location));
        Assert.Equal((Utc("2026-11-20T10:00:00"), Utc("2026-11-20T11:00:00")), (e.Start, e.End));
        Assert.Equal(("TENTATIVE", 4, "one@example.org", "FREQ=DAILY"), (e.Status, e.Sequence, e.Organizer!.Address, e.RuleText));
        Assert.Equal(Utc("2026-11-20T10:00:00"), e.RecurrenceId);
        Assert.Equal([Utc("2026-11-22T10:00:00"), Utc("2026-11-23T10:00:00"), Utc("2026-11-24T10:00:00")], e.ExceptionDates);
    }

    [Theory]
    [InlineData("DTEND:20261120T090000Z", "DURATION:PT2H", "2026-11-20T12:00:00")] // an end before the start gives way to the length
    [InlineData("DTEND:20261120T090000Z", "DURATION:-PT2H", "2026-11-20T10:00:00")] // neither is usable: no length
    [InlineData("X-A:1", "DURATION:nonsense", "2026-11-20T10:00:00")]
    public void The_End_Is_The_End_Or_The_Length_Or_Nothing(string end, string duration, string expected)
    {
        var e = ICalCodec.Parse(Ics("BEGIN:VEVENT", "UID:a", "DTSTART:20261120T100000Z", end, duration, "END:VEVENT"))!.Events.Single();

        Assert.Equal(Utc(expected), e.End);
    }

    [Fact]
    public void A_Negative_Reminder_Takes_The_Alarm_Off_One_Occurrence()
    {
        var series = Ics(
            "BEGIN:VEVENT", "UID:a", "DTSTART:20261019T100000Z", "RRULE:FREQ=WEEKLY;COUNT=3", "SUMMARY:S",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:S", "TRIGGER:-PT5M", "END:VALARM", "END:VEVENT");
        var at = Utc("2026-10-26T10:00:00");

        var text = ICalCodec.ChangeOccurrence(series, at, new CalendarEventInput("S", "", "", at, at.AddHours(1), false, "UTC", "keep", -1), TimeZoneInfo.Utc)!;

        var events = ICalCodec.Parse(text)!.Events;
        Assert.Equal(5, events.Single(e => e.RecurrenceId is null).ReminderMinutes);
        Assert.Null(events.Single(e => e.RecurrenceId is not null).ReminderMinutes);
    }
}
