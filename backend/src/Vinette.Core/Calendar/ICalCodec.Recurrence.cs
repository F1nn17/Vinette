using System.Globalization;

namespace Vinette.Core.Calendar;

/// <summary>The repeat rule and the times of an event in a range.</summary>
public static partial class ICalCodec
{
    // ----- the repeat rule -----

    private static readonly string[] Days = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>The rule text with only the characters a rule can hold (so that a copy of it cannot carry another line).</summary>
    private static string CleanRule(string text) => new([.. text.Trim().Where(c => char.IsAsciiLetterOrDigit(c) || c is ';' or '=' or ',' or '-' or '+').Take(300)]);

    /// <summary>Reads a repeat rule; null if it is outside the part Vinette expands.</summary>
    public static RecurrenceRule? ParseRule(string text)
    {
        var rule = new RuleParts();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !rule.Take(pair[0].ToUpperInvariant(), pair[1].ToUpperInvariant()))
            {
                return null;
            }
        }

        return rule.Build();
    }

    /// <summary>The parts of a rule as they are read; of a part given twice the last counts.</summary>
    private sealed class RuleParts
    {
        private readonly List<(int, int)> byDay = [];
        private readonly List<int> byMonthDay = [];
        private readonly List<int> byMonth = [];
        private string? freq;
        private int interval = 1;
        private int? count;
        private DateTimeOffset? until;
        private bool untilIsDate;
        private int weekStart = 1;

        /// <summary>Takes one part (both in upper case); false if the rule is one Vinette does not expand: hours, minutes, week numbers, year days, set positions, anything else.</summary>
        public bool Take(string key, string value)
        {
            switch (key)
            {
                case "FREQ" when value is "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY":
                    freq = value;
                    return true;
                case "INTERVAL" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i is >= 1 and <= 1000:
                    interval = i;
                    return true;
                case "COUNT" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var c) && c is >= 1 and <= 100_000:
                    count = c;
                    return true;
                case "WKST" when Array.IndexOf(Days, value) is var w and >= 0:
                    weekStart = w;
                    return true;
                case "UNTIL":
                    return TakeUntil(value);
                case "BYDAY":
                    return TakeWeekDays(value);
                case "BYMONTHDAY":
                    return TakeMonthDays(value);
                case "BYMONTH":
                    return TakeMonths(value);
                default:
                    return false;
            }
        }

        public RecurrenceRule? Build()
        {
            if (freq is null || (count is not null && until is not null) || !Expandable(freq))
            {
                return null;
            }

            return new RecurrenceRule(freq, interval, count, until, untilIsDate, [.. byDay], [.. byMonthDay.Distinct()], [.. byMonth.Distinct()], weekStart);
        }

        /// <summary>Rules that mean something other than what the expansion below does are not guessed at.</summary>
        private bool Expandable(string frequency)
        {
            var ordinals = byDay.Any(d => d.Item2 != 0);
            return frequency switch
            {
                "DAILY" => !ordinals && byMonthDay.Count == 0,
                "WEEKLY" => !ordinals && byMonthDay.Count == 0,
                "MONTHLY" => true,
                "YEARLY" => !ordinals || byMonth.Count > 0,
                _ => false,
            };
        }

        private bool TakeUntil(string value)
        {
            if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                until = new DateTimeOffset(d, TimeSpan.Zero);
                untilIsDate = true;
                return true;
            }

            if (DateTime.TryParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            {
                until = new DateTimeOffset(t, TimeSpan.Zero);
                return true;
            }

            return false;
        }

        private bool TakeWeekDays(string value)
        {
            foreach (var item in value.Split(','))
            {
                var day = item.Length < 2 ? -1 : Array.IndexOf(Days, item[^2..]);
                if (day < 0)
                {
                    return false;
                }

                var prefix = item[..^2];
                var ordinal = 0;
                if (prefix.Length > 0 && (!int.TryParse(prefix, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ordinal) || ordinal == 0 || Math.Abs(ordinal) > 5))
                {
                    return false;
                }

                byDay.Add((day, ordinal));
            }

            return true;
        }

        private bool TakeMonthDays(string value)
        {
            foreach (var item in value.Split(','))
            {
                if (!int.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var md) || md == 0 || Math.Abs(md) > 31)
                {
                    return false;
                }

                byMonthDay.Add(md);
            }

            return true;
        }

        private bool TakeMonths(string value)
        {
            foreach (var item in value.Split(','))
            {
                if (!int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m is < 1 or > 12)
                {
                    return false;
                }

                byMonth.Add(m);
            }

            return true;
        }
    }

    // ----- the times of an event in a range -----

    /// <summary>
    /// The times the events happen in [<paramref name="from"/>, <paramref name="to"/>): single events, the occurrences of series (counted in the event's own time zone, so that
    /// a meeting stays at the same hour through the change of summer time) and changed occurrences in place of the ones they replace. Called-off events and
    /// occurrences are left out. At most <paramref name="max"/> are returned, the earliest first.
    /// </summary>
    public static List<CalendarOccurrence> Expand(IEnumerable<CalendarEvent> events, DateTimeOffset from, DateTimeOffset to, int max = 2000, ExpansionBudget? budget = null)
    {
        budget ??= new ExpansionBudget(ExpansionBudget.DefaultSteps);
        var all = events.ToList();
        var replaced = all.Where(e => e.RecurrenceId is not null).Select(e => (e.Uid, At: e.RecurrenceId!.Value)).ToHashSet();
        var result = new List<CalendarOccurrence>();
        foreach (var e in all)
        {
            if (e.Cancelled)
            {
                continue;
            }

            var length = e.End - e.Start;
            var rule = e.Recurrence;
            if (rule is null || e.RecurrenceId is not null)
            {
                if (Overlaps(e.Start, e.End, from, to))
                {
                    result.Add(new CalendarOccurrence(e, e.Start, e.End, e.RecurrenceId is not null));
                }

                continue;
            }

            var zone = e.TimeZone is null ? TimeZoneInfo.Utc : FindZone(e.TimeZone) ?? TimeZoneInfo.Utc;
            var first = e.AllDay ? e.Start.UtcDateTime : TimeZoneInfo.ConvertTime(e.Start, zone).DateTime;
            var skipped = e.ExceptionDates.ToHashSet();
            foreach (var local in Instances(first, rule, budget))
            {
                var start = e.AllDay ? new DateTimeOffset(local, TimeSpan.Zero) : ToInstant(local, zone);
                if (start >= to)
                {
                    break;
                }

                if (rule.Until is { } until && (rule.UntilIsDate ? local.Date > until.UtcDateTime.Date : start > until))
                {
                    break;
                }

                if (skipped.Contains(start) || replaced.Contains((e.Uid, start)))
                {
                    continue;
                }

                var finish = Later(start, length);
                if (Overlaps(start, finish, from, to))
                {
                    result.Add(new CalendarOccurrence(e, start, finish, true));
                    if (result.Count >= max * 2)
                    {
                        break;
                    }
                }
            }
        }

        result.Sort((a, b) => a.Start.CompareTo(b.Start));
        return result.Count > max ? result[..max] : result;
    }

    private static bool Overlaps(DateTimeOffset start, DateTimeOffset end, DateTimeOffset from, DateTimeOffset to) =>
        start == end ? start >= from && start < to : start < to && end > from;

    /// <summary>The local times of a series, in order, the first being the start itself. The caller stops reading when it has enough; a rule that never yields stops by itself.</summary>
    private static IEnumerable<DateTime> Instances(DateTime first, RecurrenceRule rule, ExpansionBudget budget)
    {
        yield return first;
        var yielded = 1;
        var steps = 0;
        var time = first.TimeOfDay;
        foreach (var day in Dates(first.Date, rule, budget))
        {
            if (++steps > 200_000 || !budget.Spend())
            {
                yield break;
            }

            if (day <= first.Date)
            {
                continue;
            }

            if (rule.Count is { } count && yielded >= count)
            {
                yield break;
            }

            yielded++;
            yield return day + time;
        }
    }

    private static IEnumerable<DateTime> Dates(DateTime first, RecurrenceRule rule, ExpansionBudget budget)
    {
        for (var k = 0; k < 100_000; k++)
        {
            if (!budget.Spend())
            {
                yield break;
            }

            // Declared apart from the check: a pattern variable is unassigned once a mutation drops the break, and Stryker then skips the whole method.
            var days = Period(first, rule, k);
            if (days is null)
            {
                yield break; // past the year 9999
            }

            foreach (var day in days)
            {
                yield return day;
            }
        }
    }

    /// <summary>The days of the <paramref name="k"/>-th period of the rule from the start on, in order; null when the period is past the end of the calendar.</summary>
    private static List<DateTime>? Period(DateTime first, RecurrenceRule rule, int k)
    {
        try
        {
            var days = rule.Frequency switch
            {
                "DAILY" => DailyPeriod(first, rule, k),
                "WEEKLY" => WeeklyPeriod(first, rule, k),
                "MONTHLY" => MonthlyPeriod(first, rule, k),
                _ => YearlyPeriod(first, rule, k),
            };
            return [.. days.Where(d => d >= first).Order()];
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static IEnumerable<DateTime> DailyPeriod(DateTime first, RecurrenceRule rule, int k)
    {
        var day = first.AddDays((double)k * rule.Interval);
        var ok = (rule.ByMonth.Count == 0 || rule.ByMonth.Contains(day.Month))
            && (rule.ByDay.Count == 0 || rule.ByDay.Any(d => d.Day == (int)day.DayOfWeek));
        return ok ? [day] : [];
    }

    private static IEnumerable<DateTime> WeeklyPeriod(DateTime first, RecurrenceRule rule, int k)
    {
        var back = (((int)first.DayOfWeek - rule.WeekStart) + 7) % 7;
        var weekStart = first.AddDays(-back).AddDays(7.0 * k * rule.Interval);
        var days = rule.ByDay.Count == 0 ? [(int)first.DayOfWeek] : rule.ByDay.Select(d => d.Day).Distinct().ToList();
        foreach (var d in days)
        {
            var day = weekStart.AddDays(((d - rule.WeekStart) + 7) % 7);
            if (rule.ByMonth.Count == 0 || rule.ByMonth.Contains(day.Month))
            {
                yield return day;
            }
        }
    }

    private static IEnumerable<DateTime> MonthlyPeriod(DateTime first, RecurrenceRule rule, int k)
    {
        var month = new DateTime(first.Year, first.Month, 1).AddMonths(k * rule.Interval);
        if (rule.ByMonth.Count > 0 && !rule.ByMonth.Contains(month.Month))
        {
            return [];
        }

        return DaysOfMonth(month.Year, month.Month, first, rule);
    }

    private static IEnumerable<DateTime> YearlyPeriod(DateTime first, RecurrenceRule rule, int k)
    {
        var year = first.Year + (k * rule.Interval);
        if (year > 9999)
        {
            return [];
        }

        var months = rule.ByMonth.Count == 0 ? [first.Month] : rule.ByMonth.Order().ToList();
        return months.SelectMany(m => DaysOfMonth(year, m, first, rule));
    }

    /// <summary>The days of one month that the rule picks: by day of the month, by weekday (with an ordinal: the first, the last …), or the day of the start.</summary>
    private static IEnumerable<DateTime> DaysOfMonth(int year, int month, DateTime first, RecurrenceRule rule)
    {
        var count = DateTime.DaysInMonth(year, month);
        var picked = new SortedSet<int>();
        if (rule.ByMonthDay.Count > 0)
        {
            foreach (var n in rule.ByMonthDay)
            {
                var d = n > 0 ? n : count + 1 + n;
                if (d >= 1 && d <= count)
                {
                    _ = picked.Add(d);
                }
            }

            if (rule.ByDay.Count > 0)
            {
                _ = picked.RemoveWhere(d => rule.ByDay.All(b => b.Day != (int)new DateTime(year, month, d).DayOfWeek));
            }
        }
        else if (rule.ByDay.Count > 0)
        {
            foreach (var (weekday, ordinal) in rule.ByDay)
            {
                var matching = Enumerable.Range(1, count).Where(d => (int)new DateTime(year, month, d).DayOfWeek == weekday).ToList();
                if (ordinal == 0)
                {
                    matching.ForEach(d => picked.Add(d));
                }
                else
                {
                    var index = ordinal > 0 ? ordinal - 1 : matching.Count + ordinal;
                    if (index >= 0 && index < matching.Count)
                    {
                        _ = picked.Add(matching[index]);
                    }
                }
            }
        }
        else if (first.Day <= count)
        {
            _ = picked.Add(first.Day);
        }

        return picked.Select(d => new DateTime(year, month, d));
    }
}
