using System.Diagnostics;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>
/// Calendar files come from strangers (an invitation, an import, a shared calendar) and a rule can ask for a thousand years of days. The text is damaged in
/// many ways and every result has to be read, written back and opened over a range without an exception and in a short time; random rules are opened over
/// a range far from their start, where the work is the largest, and one request never takes more steps than its shared budget (VIN-283).
/// </summary>
public sealed class ICalFuzzTests
{
    private static readonly string[] Snippets =
    [
        "\r\nBEGIN:VEVENT\r\n", "\r\nEND:VEVENT\r\n", "\r\nRRULE:FREQ=DAILY", "\r\nRRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30", ";COUNT=99999999999", ";INTERVAL=0", ";INTERVAL=-3",
        ";UNTIL=99991231T235959Z", "\r\nRDATE:", "\r\nEXDATE:", "\r\nDTSTART;TZID=Nowhere/Land:", "\r\nDTSTART;VALUE=DATE:", "\r\nTZID:", "\r\n ", "\r\nBEGIN:VALARM\r\n",
        "\r\nTRIGGER:-P9999999D", "\r\nATTENDEE;CN=\"", "\r\nORGANIZER:mailto:", "\\n", "\\,", "\0", "\r\nDURATION:P99999999W", "\r\nRECURRENCE-ID:", ";BYDAY=-53MO,54TU,XX", ";BYSETPOS=1",
        "\r\nBEGIN:VTIMEZONE\r\n", ";WKST=ZZ", "\r\nX-" + new string('A', 500) + ":", "\r\nBEGIN:VCALENDAR\r\n",
    ];

    private static readonly string[] Seeds =
    [
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\nBEGIN:VEVENT\r\nUID:s1\r\nSEQUENCE:3\r\nSUMMARY:Standup\r\nDESCRIPTION:Daily news\\, really\r\nLOCATION:Room 1\r\n" +
        "DTSTART;TZID=Europe/Berlin:20261019T100000\r\nDTEND;TZID=Europe/Berlin:20261019T103000\r\nRRULE:FREQ=WEEKLY;COUNT=6;BYDAY=MO,WE\r\nEXDATE;TZID=Europe/Berlin:20261021T100000\r\n" +
        "ATTENDEE;PARTSTAT=ACCEPTED;CN=\"Friend, A\":mailto:friend@example.org\r\nORGANIZER:mailto:me@example.org\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:x\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT\r\n" +
        "BEGIN:VEVENT\r\nUID:s1\r\nRECURRENCE-ID;TZID=Europe/Berlin:20261026T100000\r\nDTSTART;TZID=Europe/Berlin:20261026T110000\r\nSUMMARY:Moved\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n",
        "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:a2\r\nDTSTART;VALUE=DATE:20261224\r\nDTEND;VALUE=DATE:20261226\r\nRRULE:FREQ=YEARLY;BYMONTH=12;BYMONTHDAY=24\r\nSUMMARY:Holiday\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n",
        "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:m3\r\nDTSTART:20260131T090000Z\r\nDURATION:PT1H\r\nRRULE:FREQ=MONTHLY;BYDAY=-1FR;UNTIL=20300101T000000Z\r\nSUMMARY:Long line " + new string('x', 300) + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n",
    ];

    private static readonly DateTimeOffset From = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset To = new(2032, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_Damaged_Calendar_Is_Read_Written_And_Opened_Without_An_Exception_Quick() => DamagedCalendars(FuzzSupport.Quick);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void A_Damaged_Calendar_Is_Read_Written_And_Opened_Without_An_Exception_Long() => DamagedCalendars(FuzzSupport.Long);

    private static void DamagedCalendars(int rounds)
    {
        var random = new Random(20261220);
        for (var round = 0; round < rounds; round++)
        {
            var text = FuzzSupport.Mutate(Seeds[round % Seeds.Length], random, Snippets);
            FuzzSupport.Within($"round {round}", () =>
            {
                if (ICalCodec.Parse(text) is not { } file)
                {
                    return;
                }

                var budget = new ExpansionBudget(ExpansionBudget.DefaultSteps);
                _ = ICalCodec.Expand(file.Events, From, To, 500, budget);
                foreach (var e in file.Events.Take(3))
                {
                    _ = ICalCodec.Write(e.Uid, new CalendarEventInput(e.Summary, e.Description, e.Location, e.Start, e.End < e.Start ? e.Start : e.End, e.AllDay, e.TimeZone, "none"));
                }
            });
        }
    }

    [Fact]
    public void A_Random_Rule_Opened_Far_From_Its_Start_Stays_Within_The_Time_Quick() => RandomRules(FuzzSupport.Quick);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void A_Random_Rule_Opened_Far_From_Its_Start_Stays_Within_The_Time_Long() => RandomRules(FuzzSupport.Long / 4);

    private static void RandomRules(int rounds)
    {
        var random = new Random(77);
        string[] frequencies = ["DAILY", "WEEKLY", "MONTHLY", "YEARLY", "SECONDLY", "daily", string.Empty];
        string[] days = ["MO", "TU", "WE", "TH", "FR", "SA", "SU", "1MO", "-1FR", "5SU", "-5MO", "0MO", "ZZ"];
        for (var round = 0; round < rounds; round++)
        {
            var rule = $"FREQ={frequencies[random.Next(frequencies.Length)]}";
            if (random.Next(2) == 0)
            {
                rule += $";INTERVAL={random.Next(-2, 400)}";
            }

            if (random.Next(2) == 0)
            {
                rule += $";COUNT={random.Next(-1, 3)}{(random.Next(3) == 0 ? "00000" : string.Empty)}";
            }

            if (random.Next(3) == 0)
            {
                rule += ";BYDAY=" + string.Join(',', Enumerable.Range(0, random.Next(1, 5)).Select(_ => days[random.Next(days.Length)]));
            }

            if (random.Next(3) == 0)
            {
                rule += ";BYMONTHDAY=" + string.Join(',', Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(-33, 34)));
            }

            if (random.Next(3) == 0)
            {
                rule += ";BYMONTH=" + string.Join(',', Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(-1, 14)));
            }

            if (random.Next(4) == 0)
            {
                rule += ";UNTIL=" + (random.Next(2) == 0 ? "20991231" : "19700101T000000Z");
            }

            var start = random.Next(3) switch { 0 => "19700101T000000Z", 1 => "00010101T000000Z", _ => "20260101T090000Z" };
            var text = $"BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:r\r\nDTSTART:{start}\r\nDTEND:{start}\r\nRRULE:{rule}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
            FuzzSupport.Within(rule, () =>
            {
                _ = ICalCodec.ParseRule(rule);
                if (ICalCodec.Parse(text) is { } file)
                {
                    _ = ICalCodec.Expand(file.Events, new DateTimeOffset(2090, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2091, 1, 1, 0, 0, 0, TimeSpan.Zero), 2000);
                }
            });
        }
    }

    /// <summary>A file of the most events, each a series that has to be counted from far back to the range asked for.</summary>
    internal static string HostileFile(string rule, int events = ICalCodec.MaxEvents)
    {
        var text = new System.Text.StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n");
        for (var i = 0; i < events; i++)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"BEGIN:VEVENT\r\nUID:h{i}\r\nDTSTART:00010101T000000Z\r\nDTEND:00010101T010000Z\r\nRRULE:{rule}\r\nEND:VEVENT\r\n");
        }

        return text.Append("END:VCALENDAR\r\n").ToString();
    }

    [Fact]
    public void One_Budget_Covers_All_The_Series_Of_A_Request_Not_Each_Event()
    {
        var file = ICalCodec.Parse(HostileFile("FREQ=DAILY"))!;
        Assert.True(file.Events.Count >= 100);
        var from = new DateTimeOffset(2300, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var budget = new ExpansionBudget(50_000);

        var watch = Stopwatch.StartNew();
        var found = ICalCodec.Expand(file.Events, from, from.AddDays(30), 2000, budget);

        Assert.True(budget.Exhausted);
        Assert.Equal(0, budget.Remaining);
        Assert.Empty(found); // the first series alone is more than the budget: the rest are not opened
        Assert.True(watch.Elapsed < FuzzSupport.PerInput, $"took {watch.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public void A_Request_With_Light_Series_Is_Not_Cut()
    {
        var file = ICalCodec.Parse(HostileFile("FREQ=WEEKLY;COUNT=10", 50).Replace("00010101", "20260105", StringComparison.Ordinal))!;
        var budget = new ExpansionBudget(ExpansionBudget.DefaultSteps);

        var found = ICalCodec.Expand(file.Events, From, To, 2000, budget);

        Assert.False(budget.Exhausted);
        Assert.Equal(500, found.Count);
    }

    /// <summary>
    /// The measurement behind the default budget (docs/performance.md): the largest request the limits allow for one file (500 events, 200 000 steps each),
    /// opened without a shared budget. It prints the steps and the time; the assertion is only that it ends.
    /// </summary>
    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void The_Worst_Case_Of_One_File_Without_A_Shared_Budget_Is_Measured()
    {
        var file = ICalCodec.Parse(HostileFile("FREQ=DAILY"))!;
        var from = new DateTimeOffset(2300, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var budget = new ExpansionBudget(long.MaxValue);

        var watch = Stopwatch.StartNew();
        _ = ICalCodec.Expand(file.Events, from, from.AddDays(30), 2000, budget);

        var steps = long.MaxValue - budget.Remaining;
        Console.WriteLine($"MEASURE events={file.Events.Count} steps={steps} seconds={watch.Elapsed.TotalSeconds:F2} per-million={watch.Elapsed.TotalSeconds / (steps / 1e6):F3}");
        Assert.True(steps > 0);
    }
}
