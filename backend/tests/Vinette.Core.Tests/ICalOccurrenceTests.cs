using System.Globalization;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>Changing one occurrence of a series, ending a series, "this and the following" and reminders (VIN-262, VIN-263).</summary>
public sealed class ICalOccurrenceTests
{
    private static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static string Ics(params string[] events) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";

    private static string Event(params string[] lines) => "BEGIN:VEVENT\r\n" + string.Join("\r\n", lines) + "\r\nEND:VEVENT\r\n";

    /// <summary>Six Mondays at 10:00 in Berlin from 19 October 2026 (the summer time ends on 25 October), with a guest and an alarm.</summary>
    private static string Series(string rule = "FREQ=WEEKLY;COUNT=6") => Ics(Event(
        "UID:s1", "SEQUENCE:3", "SUMMARY:Standup", "DESCRIPTION:Daily news", "LOCATION:Room 1",
        "DTSTART;TZID=Europe/Berlin:20261019T100000", "DTEND;TZID=Europe/Berlin:20261019T103000",
        "RRULE:" + rule,
        "ATTENDEE;PARTSTAT=ACCEPTED:mailto:friend@example.org",
        "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Alarm text", "TRIGGER:-PT15M", "END:VALARM"));

    private static readonly DateTimeOffset Oct19 = Utc("2026-10-19T08:00:00");
    private static readonly DateTimeOffset Oct26 = Utc("2026-10-26T09:00:00");
    private static readonly DateTimeOffset Nov02 = Utc("2026-11-02T09:00:00");

    private static CalendarEventInput Input(string summary = "Changed", DateTimeOffset? start = null, DateTimeOffset? end = null, bool allDay = false, string repeat = "keep", int? reminder = null) =>
        new(summary, "New text", "Room 2", start ?? Oct26, end ?? Oct26.AddMinutes(30), allDay, "Europe/Berlin", repeat, reminder);

    private static List<CalendarOccurrence> Times(string text) =>
        ICalCodec.Expand(ICalCodec.Parse(text, Berlin)!.Events, Utc("2026-10-01T00:00:00"), Utc("2027-01-01T00:00:00"));

    private static string Stamp(CalendarOccurrence o) => o.Start.UtcDateTime.ToString("MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    // ----- one occurrence -----

    [Fact]
    public void One_Occurrence_Can_Be_Changed_While_The_Others_Stay()
    {
        var text = ICalCodec.ChangeOccurrence(Series(), Oct26, Input(start: Utc("2026-10-26T11:00:00"), end: Utc("2026-10-26T11:45:00")), Berlin)!;

        var times = Times(text);
        Assert.Equal(["10-19T08:00", "10-26T11:00", "11-02T09:00", "11-09T09:00", "11-16T09:00", "11-23T09:00"], times.Select(Stamp));
        var moved = times[1];
        Assert.Equal("Changed", moved.Event.Summary);
        Assert.Equal(TimeSpan.FromMinutes(45), moved.End - moved.Start);
        Assert.Equal(Oct26, moved.Event.RecurrenceId);
        Assert.Equal("Standup", times[0].Event.Summary);
        Assert.Contains("RECURRENCE-ID;TZID=Europe/Berlin:20261026T100000", text, StringComparison.Ordinal);
        Assert.Contains("RRULE:FREQ=WEEKLY;COUNT=6", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Changed_Occurrence_Keeps_The_People_And_The_Alarm_Of_The_Series()
    {
        var text = ICalCodec.ChangeOccurrence(Series(), Oct26, Input(), Berlin)!;

        var changed = ICalCodec.Parse(text, Berlin)!.Events.Single(e => e.RecurrenceId is not null);
        Assert.Equal("friend@example.org", Assert.Single(changed.Attendees).Address);
        Assert.Equal(15, changed.ReminderMinutes);
        Assert.Equal("New text", changed.Description);
    }

    [Fact]
    public void Changing_The_Same_Occurrence_Again_Replaces_The_First_Change()
    {
        var once = ICalCodec.ChangeOccurrence(Series(), Oct26, Input("First"), Berlin)!;
        var twice = ICalCodec.ChangeOccurrence(once, Oct26, Input("Second"), Berlin)!;

        var events = ICalCodec.Parse(twice, Berlin)!.Events;
        Assert.Equal(2, events.Count);
        Assert.Equal("Second", events.Single(e => e.RecurrenceId is not null).Summary);
        Assert.Equal(5, events.Single(e => e.RecurrenceId is not null).Sequence);
    }

    [Fact]
    public void A_Reminder_Of_The_Change_Replaces_The_Plain_Alarm_Of_The_Occurrence_Only()
    {
        var text = ICalCodec.ChangeOccurrence(Series(), Oct26, Input(reminder: 60), Berlin)!;

        var file = ICalCodec.Parse(text, Berlin)!;
        Assert.Equal(60, file.Events.Single(e => e.RecurrenceId is not null).ReminderMinutes);
        Assert.Equal(15, file.Events.Single(e => e.RecurrenceId is null).ReminderMinutes);
    }

    [Fact]
    public void A_Time_The_Series_Does_Not_Have_Cannot_Be_Changed_Or_Left_Out()
    {
        var notATime = Utc("2026-10-27T09:00:00");

        Assert.Null(ICalCodec.ChangeOccurrence(Series(), notATime, Input(), Berlin));
        Assert.Null(ICalCodec.RemoveOccurrence(Series(), notATime, Berlin));
        Assert.Null(ICalCodec.EndSeriesBefore(Series(), notATime, Berlin));
        Assert.Null(ICalCodec.ChangeOccurrence(Series(), Utc("2026-10-12T08:00:00"), Input(), Berlin)); // before the first
        Assert.Null(ICalCodec.ChangeOccurrence(Series(), Utc("2027-02-01T09:00:00"), Input(), Berlin)); // after the last (COUNT)
        Assert.Null(ICalCodec.ChangeOccurrence(Series(), Utc("9999-01-01T09:00:00"), Input(), Berlin)); // far away: refused without counting
    }

    [Fact]
    public void A_Single_Event_Has_No_Occurrences_To_Change()
    {
        var single = Ics(Event("UID:one", "SUMMARY:Once", "DTSTART:20261019T080000Z", "DTEND:20261019T090000Z"));

        Assert.Null(ICalCodec.ChangeOccurrence(single, Oct19, Input(), Berlin));
        Assert.Null(ICalCodec.RemoveOccurrence(single, Oct19, Berlin));
    }

    [Fact]
    public void A_Whole_Day_Change_Of_A_Timed_Series_Is_Refused()
    {
        Assert.Null(ICalCodec.ChangeOccurrence(Series(), Oct26, Input(allDay: true), Berlin));
    }

    [Fact]
    public void An_Occurrence_That_Is_Left_Out_Cannot_Be_Changed_And_Is_Gone_From_The_Range()
    {
        var text = ICalCodec.RemoveOccurrence(Series(), Oct26, Berlin)!;

        Assert.Equal(["10-19T08:00", "11-02T09:00", "11-09T09:00", "11-16T09:00", "11-23T09:00"], Times(text).Select(Stamp));
        Assert.Contains("EXDATE;TZID=Europe/Berlin:20261026T100000", text, StringComparison.Ordinal);
        Assert.Contains("SEQUENCE:4", text, StringComparison.Ordinal);
        Assert.Null(ICalCodec.ChangeOccurrence(text, Oct26, Input(), Berlin));
        Assert.Null(ICalCodec.RemoveOccurrence(text, Oct26, Berlin));
    }

    [Fact]
    public void Leaving_Out_A_Changed_Occurrence_Takes_Its_Change_Away_Too()
    {
        var changed = ICalCodec.ChangeOccurrence(Series(), Oct26, Input(), Berlin)!;

        var text = ICalCodec.RemoveOccurrence(changed, Oct26, Berlin)!;

        Assert.DoesNotContain("RECURRENCE-ID", text, StringComparison.Ordinal);
        Assert.Equal(5, Times(text).Count);
    }

    [Fact]
    public void The_Time_Is_Written_The_Way_The_Series_Writes_Its_Start()
    {
        var utc = Ics(Event("UID:u", "SUMMARY:S", "DTSTART:20261019T080000Z", "DTEND:20261019T090000Z", "RRULE:FREQ=DAILY;COUNT=3"));
        var day = Ics(Event("UID:d", "SUMMARY:D", "DTSTART;VALUE=DATE:20261019", "DTEND;VALUE=DATE:20261020", "RRULE:FREQ=DAILY;COUNT=3"));

        Assert.Contains("EXDATE:20261020T080000Z", ICalCodec.RemoveOccurrence(utc, Utc("2026-10-20T08:00:00"), Berlin)!, StringComparison.Ordinal);
        Assert.Contains("EXDATE;VALUE=DATE:20261020", ICalCodec.RemoveOccurrence(day, Utc("2026-10-20T00:00:00"), Berlin)!, StringComparison.Ordinal);
    }

    // ----- this and the following -----

    [Fact]
    public void The_Series_Can_Be_Ended_Before_An_Occurrence()
    {
        var changed = ICalCodec.ChangeOccurrence(Series(), Nov02, Input(start: Nov02, end: Nov02.AddMinutes(30)), Berlin)!;

        var text = ICalCodec.EndSeriesBefore(changed, Oct26, Berlin)!;

        Assert.Equal(["10-19T08:00"], Times(text).Select(Stamp));
        Assert.Contains("UNTIL=20261026T085959Z", text, StringComparison.Ordinal);
        Assert.DoesNotContain("COUNT=", text, StringComparison.Ordinal);
        Assert.DoesNotContain("RECURRENCE-ID", text, StringComparison.Ordinal); // the change after the cut means nothing now
        Assert.Contains("SEQUENCE:4", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Whole_Day_Series_Ends_On_The_Day_Before()
    {
        var days = Ics(Event("UID:d", "SUMMARY:D", "DTSTART;VALUE=DATE:20261019", "DTEND;VALUE=DATE:20261020", "RRULE:FREQ=DAILY;COUNT=5"));

        var text = ICalCodec.EndSeriesBefore(days, Utc("2026-10-22T00:00:00"), Berlin)!;

        Assert.Contains("UNTIL=20261021", text, StringComparison.Ordinal);
        Assert.Equal(3, ICalCodec.Expand(ICalCodec.Parse(text, Berlin)!.Events, Utc("2026-10-01T00:00:00"), Utc("2026-12-01T00:00:00")).Count);
    }

    [Fact]
    public void A_Left_Out_Time_After_The_Cut_Is_Dropped_And_One_Before_It_Stays()
    {
        var out1 = ICalCodec.RemoveOccurrence(Series(), Nov02, Berlin)!;
        var out2 = ICalCodec.RemoveOccurrence(out1, Utc("2026-11-16T09:00:00"), Berlin)!;
        var cut = ICalCodec.EndSeriesBefore(out2, Utc("2026-11-09T09:00:00"), Berlin)!;

        Assert.Contains("20261102T100000", cut, StringComparison.Ordinal);
        Assert.DoesNotContain("20261116T100000", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void Changing_This_And_The_Following_Splits_The_Series_In_Two()
    {
        var split = ICalCodec.SplitFrom(Series(), Nov02, Input("Retro", start: Utc("2026-11-02T13:00:00"), end: Utc("2026-11-02T14:00:00")), "s2", Berlin)!;

        var before = Times(split.OldText);
        Assert.Equal(["10-19T08:00", "10-26T09:00"], before.Select(Stamp));
        var after = Times(split.NewText);
        Assert.Equal(["11-02T13:00", "11-09T13:00", "11-16T13:00", "11-23T13:00"], after.Select(Stamp));
        var made = ICalCodec.Parse(split.NewText, Berlin)!.Events.Single();
        Assert.Equal("s2", made.Uid);
        Assert.Equal("Retro", made.Summary);
        Assert.Equal(4, made.Recurrence!.Count); // what is left of the six
        Assert.Equal("friend@example.org", Assert.Single(made.Attendees).Address);
        Assert.Equal(15, made.ReminderMinutes);
        Assert.Equal("s1", ICalCodec.Parse(split.OldText, Berlin)!.Events.Single().Uid);
    }

    [Fact]
    public void The_New_Series_Starts_Without_The_Changes_And_The_Left_Out_Times_Of_The_Old_One()
    {
        var text = ICalCodec.RemoveOccurrence(ICalCodec.ChangeOccurrence(Series(), Nov02, Input(start: Nov02, end: Nov02.AddMinutes(30)), Berlin)!, Utc("2026-11-09T09:00:00"), Berlin)!;

        var split = ICalCodec.SplitFrom(text, Oct26, Input(), "s2", Berlin)!;

        Assert.DoesNotContain("RECURRENCE-ID", split.NewText, StringComparison.Ordinal);
        Assert.DoesNotContain("EXDATE", split.NewText, StringComparison.Ordinal);
        Assert.DoesNotContain("RECURRENCE-ID", split.OldText, StringComparison.Ordinal);
    }

    [Fact]
    public void A_New_Repeat_Rule_Replaces_The_Old_One_In_The_New_Series()
    {
        var split = ICalCodec.SplitFrom(Series(), Oct26, Input(repeat: "daily"), "s2", Berlin)!;

        var rule = ICalCodec.Parse(split.NewText, Berlin)!.Events.Single().Recurrence!;
        Assert.Equal("DAILY", rule.Frequency);
        Assert.Null(rule.Count);
    }

    [Fact]
    public void Splitting_At_A_Time_That_Is_Not_One_Is_Refused()
    {
        Assert.Null(ICalCodec.SplitFrom(Series(), Utc("2026-10-27T09:00:00"), Input(), "s2", Berlin));
    }

    [Fact]
    public void The_View_Of_An_Occurrence_Is_The_Series_At_That_Time_Or_Its_Change()
    {
        var plain = ICalCodec.OccurrenceView(Series(), Oct26, Berlin)!;
        Assert.Equal(Oct26, plain.Start);
        Assert.Equal(Oct26.AddMinutes(30), plain.End);
        Assert.Equal("Standup", plain.Summary);

        var changed = ICalCodec.OccurrenceView(ICalCodec.ChangeOccurrence(Series(), Oct26, Input("Moved"), Berlin)!, Oct26, Berlin)!;
        Assert.Equal("Moved", changed.Summary);
        Assert.Equal("FREQ=WEEKLY;COUNT=6", changed.RuleText);

        Assert.Null(ICalCodec.OccurrenceView(Series(), Utc("2026-10-27T09:00:00"), Berlin));
    }

    // ----- reminders -----

    private static string WithAlarm(params string[] alarm) => Ics(Event(["UID:a", "SUMMARY:Real title", "DESCRIPTION:Real text", "DTSTART:20261019T080000Z", "DTEND:20261019T090000Z", "BEGIN:VALARM", .. alarm, "END:VALARM"]));

    [Theory]
    [InlineData("-PT15M", 15)]
    [InlineData("-PT1H", 60)]
    [InlineData("-P1D", 1440)]
    [InlineData("-P1W", 10080)]
    [InlineData("-PT0S", 0)]
    [InlineData("-PT90S", 2)]
    public void A_Plain_Alarm_Before_The_Start_Is_A_Reminder_In_Minutes(string trigger, int minutes)
    {
        var e = ICalCodec.Parse(WithAlarm("ACTION:DISPLAY", "DESCRIPTION:Alarm", "TRIGGER:" + trigger), Berlin)!.Events.Single();

        Assert.Equal(minutes, e.ReminderMinutes);
        Assert.False(e.OtherAlarms);
    }

    [Theory]
    [InlineData("ACTION:EMAIL", "TRIGGER:-PT15M")]
    [InlineData("ACTION:DISPLAY", "TRIGGER:PT15M")] // after the start
    [InlineData("ACTION:DISPLAY", "TRIGGER;RELATED=END:-PT15M")]
    [InlineData("ACTION:DISPLAY", "TRIGGER;VALUE=DATE-TIME:20261019T074500Z")]
    [InlineData("ACTION:DISPLAY", "TRIGGER:-P100W")] // more than four weeks
    [InlineData("ACTION:DISPLAY", "TRIGGER:rubbish")]
    public void An_Alarm_Of_Another_Kind_Is_Not_A_Reminder_But_Is_Known_To_Be_There(string action, string trigger)
    {
        var e = ICalCodec.Parse(WithAlarm(action, "DESCRIPTION:Alarm", trigger), Berlin)!.Events.Single();

        Assert.Null(e.ReminderMinutes);
        Assert.True(e.OtherAlarms);
    }

    [Fact]
    public void The_Text_Of_An_Alarm_Is_Never_Taken_For_The_Text_Of_The_Event()
    {
        var e = ICalCodec.Parse(WithAlarm("ACTION:DISPLAY", "DESCRIPTION:Alarm text", "SUMMARY:Alarm title", "TRIGGER:-PT15M"), Berlin)!.Events.Single();

        Assert.Equal("Real title", e.Summary);
        Assert.Equal("Real text", e.Description);
    }

    [Fact]
    public void A_Second_Alarm_Makes_The_Event_Show_Other_Alarms()
    {
        var text = Ics(Event("UID:a", "DTSTART:20261019T080000Z", "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER:-PT15M", "END:VALARM", "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER:-PT1H", "END:VALARM"));

        var e = ICalCodec.Parse(text, Berlin)!.Events.Single();

        Assert.Equal(15, e.ReminderMinutes);
        Assert.True(e.OtherAlarms);
    }

    [Fact]
    public void A_New_Event_Gets_The_Reminder_It_Was_Asked_For()
    {
        var text = ICalCodec.Write("n", Input(repeat: "none", reminder: 30));

        Assert.Contains("BEGIN:VALARM", text, StringComparison.Ordinal);
        Assert.Contains("TRIGGER:-PT30M", text, StringComparison.Ordinal);
        Assert.Equal(30, ICalCodec.Parse(text, Berlin)!.Events.Single().ReminderMinutes);
        Assert.DoesNotContain("VALARM", ICalCodec.Write("n", Input(repeat: "none")), StringComparison.Ordinal);
        Assert.DoesNotContain("VALARM", ICalCodec.Write("n", Input(repeat: "none", reminder: CalendarEventInput.NoReminder)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1440, "-P1D")]
    [InlineData(120, "-PT2H")]
    [InlineData(45, "-PT45M")]
    [InlineData(0, "-PT0S")]
    [InlineData(20160, "-P2W")]
    public void The_Lead_Is_Written_In_The_Plainest_Exact_Unit(int minutes, string trigger)
    {
        Assert.Contains("TRIGGER:" + trigger, ICalCodec.Write("n", Input(repeat: "none", reminder: minutes)), StringComparison.Ordinal);
    }

    [Fact]
    public void Changing_The_Reminder_Replaces_The_Plain_Alarm_And_Leaves_The_Other_Alarms()
    {
        var stored = Ics(Event("UID:a", "SEQUENCE:0", "SUMMARY:S", "DTSTART:20261019T080000Z", "DTEND:20261019T090000Z",
            "BEGIN:VALARM", "ACTION:EMAIL", "DESCRIPTION:Mail", "TRIGGER:-PT5M", "END:VALARM",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Plain", "TRIGGER:-PT15M", "END:VALARM"));

        var text = ICalCodec.Write("a", Input(repeat: "none", reminder: 120), stored);

        var e = ICalCodec.Parse(text, Berlin)!.Events.Single();
        Assert.Equal(120, e.ReminderMinutes);
        Assert.True(e.OtherAlarms);
        Assert.Contains("ACTION:EMAIL", text, StringComparison.Ordinal);
        Assert.DoesNotContain("TRIGGER:-PT15M", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Taking_The_Reminder_Away_Leaves_The_Other_Alarms_And_Not_Asking_Leaves_All()
    {
        var stored = Ics(Event("UID:a", "SEQUENCE:0", "SUMMARY:S", "DTSTART:20261019T080000Z", "DTEND:20261019T090000Z",
            "BEGIN:VALARM", "ACTION:EMAIL", "DESCRIPTION:Mail", "TRIGGER:-PT5M", "END:VALARM",
            "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Plain", "TRIGGER:-PT15M", "END:VALARM"));

        var none = ICalCodec.Parse(ICalCodec.Write("a", Input(repeat: "none", reminder: CalendarEventInput.NoReminder), stored), Berlin)!.Events.Single();
        var kept = ICalCodec.Parse(ICalCodec.Write("a", Input(repeat: "none"), stored), Berlin)!.Events.Single();

        Assert.Null(none.ReminderMinutes);
        Assert.True(none.OtherAlarms);
        Assert.Equal(15, kept.ReminderMinutes);
        Assert.True(kept.OtherAlarms);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(40_320, true)]
    [InlineData(40_321, false)]
    [InlineData(-2, false)]
    public void The_Reminder_Is_At_Most_Four_Weeks(int minutes, bool valid)
    {
        Assert.Equal(valid, Input(reminder: minutes).IsValid(out _));
    }
}
