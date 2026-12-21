using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Vinette.Core.Calendar;

/// <summary>
/// Reads and writes the part of iCalendar (RFC 5545) and iTIP (RFC 5546) that Vinette shows and answers: events with times, time zones, simple repeats, an
/// organizer and attendees, and the answer to an invitation. An event that comes from outside (a mail, a calendar server) is untrusted: its size, the number of
/// lines and of events are bounded, and nothing in it is ever executed or fetched (no <c>ATTACH</c>, no links; an alarm is read only for the time before the start it fires at). What else a stored event holds
/// (alarms, categories, properties of other programs) is kept as it was when an event is changed.
/// </summary>
public static partial class ICalCodec
{
    /// <summary>The largest text read, in characters.</summary>
    public const int MaxTextLength = 1_000_000;

    /// <summary>The most events one text yields (the rest is left out).</summary>
    public const int MaxEvents = 500;

    /// <summary>The most attendees one event yields.</summary>
    public const int MaxAttendees = 200;

    private const int MaxLines = 20_000;
    private const int MaxExceptionDates = 1000;
    private const int MaxAlarms = 20;

    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Zones = new(StringComparer.Ordinal);

    /// <summary>One line of the text, unfolded: the name, the parameters (names upper case, values without quotes) and the raw value.</summary>
    private sealed record Line(string Name, IReadOnlyDictionary<string, string> Params, string Value, string Raw);

    // ----- time zones -----

    /// <summary>The time zone of this machine called <paramref name="id"/> (an IANA name such as <c>Europe/Moscow</c>, or a Windows name); null if there is none.</summary>
    public static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100 || id.Any(char.IsControl))
        {
            return null;
        }

        if (Zones.TryGetValue(id, out var known))
        {
            return known;
        }

        // Some programs write the zone with a path in front of it (/mozilla.org/20050126_1/Europe/Berlin).
        var candidates = new List<string> { id };
        if (id.StartsWith('/'))
        {
            var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                candidates.Add(parts[^2] + "/" + parts[^1]);
            }

            if (parts.Length >= 1)
            {
                candidates.Add(parts[^1]);
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(candidate);
                if (Zones.Count < 2000)
                {
                    Zones[id] = zone;
                }

                return zone;
            }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException
                or System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // try the next spelling (on Linux a directory such as "Europe" is found but cannot be read)
            }
        }

        return null;
    }

    /// <summary>The name of a zone as other programs know it (IANA where this machine uses Windows names).</summary>
    private static string ZoneName(TimeZoneInfo zone) =>
        zone.HasIanaId || !TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? zone.Id : iana;

    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(unspecified) ? zone.BaseUtcOffset : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset).ToUniversalTime();
    }

    // ----- reading -----

    /// <summary>
    /// Reads an iCalendar text; null if it is not one or holds no event. A time without a zone (a "floating" time) is taken in <paramref name="defaultZone"/> (UTC if
    /// none); a zone this machine does not know is treated the same way. Events without a <c>UID</c> or a start are left out.
    /// </summary>
    public static CalendarFile? Parse(string text, TimeZoneInfo? defaultZone = null)
    {
        if (text.Length is 0 or > MaxTextLength)
        {
            return null;
        }

        var zone = defaultZone ?? TimeZoneInfo.Utc;
        var lines = Lines(text);
        if (lines.Count < 2 || lines[0].Name != "BEGIN" || !lines[0].Value.Equals("VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? method = null;
        var events = new List<CalendarEvent>();
        var depth = 0;
        List<Line>? current = null;
        List<List<Line>> alarms = [];
        List<Line>? alarm = null;
        foreach (var line in lines)
        {
            if (line.Name == "BEGIN")
            {
                depth++;
                if (depth == 2 && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    current = [];
                    alarms = [];
                }
                else if (depth == 3 && current is not null && line.Value.Equals("VALARM", StringComparison.OrdinalIgnoreCase))
                {
                    alarm = [];
                }

                continue;
            }

            if (line.Name == "END")
            {
                if (depth == 3 && alarm is not null && line.Value.Equals("VALARM", StringComparison.OrdinalIgnoreCase))
                {
                    if (alarms.Count < MaxAlarms)
                    {
                        alarms.Add(alarm);
                    }

                    alarm = null;
                }

                if (depth == 2 && current is not null && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    if (events.Count < MaxEvents && BuildEvent(current, zone, alarms) is { } built)
                    {
                        events.Add(built);
                    }

                    current = null;
                }

                depth--;
                if (depth <= 0)
                {
                    break;
                }

                continue;
            }

            if (depth == 1 && line.Name == "METHOD")
            {
                method ??= line.Value.Trim().ToUpperInvariant();
            }
            else if (depth == 2 && current is not null)
            {
                current.Add(line);
            }
            else if (depth == 3 && alarm is not null && alarm.Count < 20)
            {
                alarm.Add(line);
            }
        }

        return events.Count == 0 ? null : new CalendarFile(method is { Length: <= 20 } ? method : null, events);
    }

    private static CalendarEvent? BuildEvent(List<Line> lines, TimeZoneInfo fallback, List<List<Line>> alarms)
    {
        string? uid = null;
        Line? start = null, end = null, duration = null, rule = null, recurrenceId = null, organizer = null;
        var exdates = new List<Line>();
        var attendees = new List<Line>();
        string summary = string.Empty, description = string.Empty, location = string.Empty, status = "CONFIRMED";
        var sequence = 0;
        foreach (var line in lines)
        {
            switch (line.Name)
            {
                case "UID":
                    uid ??= Unescape(line.Value).Trim();
                    break;
                case "SUMMARY":
                    summary = Cut(Unescape(line.Value).Trim(), CalendarEventInput.MaxSummary);
                    break;
                case "DESCRIPTION":
                    description = Cut(Unescape(line.Value), CalendarEventInput.MaxDescription);
                    break;
                case "LOCATION":
                    location = Cut(Unescape(line.Value).Trim(), CalendarEventInput.MaxLocation);
                    break;
                case "DTSTART":
                    start ??= line;
                    break;
                case "DTEND":
                    end ??= line;
                    break;
                case "DURATION":
                    duration ??= line;
                    break;
                case "RRULE":
                    rule ??= line;
                    break;
                case "RECURRENCE-ID":
                    recurrenceId ??= line;
                    break;
                case "EXDATE":
                    exdates.Add(line);
                    break;
                case "ORGANIZER":
                    organizer ??= line;
                    break;
                case "ATTENDEE" when attendees.Count < MaxAttendees:
                    attendees.Add(line);
                    break;
                case "STATUS":
                    if (line.Value.Trim().ToUpperInvariant() is "CONFIRMED" or "TENTATIVE" or "CANCELLED")
                    {
                        status = line.Value.Trim().ToUpperInvariant();
                    }

                    break;
                case "SEQUENCE" when int.TryParse(line.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n):
                    sequence = n;
                    break;
            }
        }

        if (string.IsNullOrEmpty(uid) || uid.Length > 500 || start is null || ReadMoment(start, fallback) is not { } first)
        {
            return null;
        }

        var startInstant = first.Instant;
        DateTimeOffset endInstant;
        if (end is not null && ReadMoment(end, fallback) is { } last && last.Instant >= startInstant)
        {
            endInstant = last.Instant;
        }
        else if (duration is not null && ReadDuration(duration.Value) is { } span && span >= TimeSpan.Zero)
        {
            endInstant = startInstant + span;
        }
        else
        {
            endInstant = first.AllDay ? startInstant.AddDays(1) : startInstant;
        }

        if (first.AllDay && endInstant <= startInstant)
        {
            endInstant = startInstant.AddDays(1);
        }

        RecurrenceRule? recurrence = null;
        var unsupported = false;
        string? ruleText = null;
        if (rule is not null)
        {
            ruleText = CleanRule(rule.Value);
            recurrence = ParseRule(ruleText);
            unsupported = recurrence is null;
        }

        int? reminder = alarms.Select(PlainReminder).FirstOrDefault(m => m is not null);
        var skipped = new List<DateTimeOffset>();
        foreach (var line in exdates)
        {
            foreach (var piece in line.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (skipped.Count < MaxExceptionDates && ReadMoment(line with { Value = piece }, fallback) is { } moment)
                {
                    skipped.Add(moment.Instant);
                }
            }
        }

        DateTimeOffset? recurrenceInstant = recurrenceId is not null && ReadMoment(recurrenceId, fallback) is { } rid ? rid.Instant : null;
        return new CalendarEvent(
            uid,
            sequence,
            summary,
            description,
            location,
            startInstant,
            endInstant,
            first.AllDay,
            first.AllDay || first.IsUtc ? null : ZoneName(first.Zone!),
            recurrence,
            unsupported,
            ruleText,
            skipped,
            recurrenceInstant,
            status,
            organizer is null ? null : Person(organizer, attendee: false),
            [.. attendees.Select(a => Person(a, attendee: true))],
            reminder,
            alarms.Count > (reminder is null ? 0 : 1));
    }

    /// <summary>
    /// The lead of an alarm that Vinette manages: one that shows or sounds (<c>DISPLAY</c> or <c>AUDIO</c>) a set time before the start (a negative or zero
    /// <c>TRIGGER</c> duration related to the start), in whole minutes (rounded up); null for any other alarm (e-mail, after the start, relative to the end, at a fixed time).
    /// </summary>
    private static int? PlainReminder(List<Line> alarm)
    {
        var action = alarm.FirstOrDefault(l => l.Name == "ACTION")?.Value.Trim();
        if (action is null || !(action.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase) || action.Equals("AUDIO", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (alarm.Count(l => l.Name == "TRIGGER") != 1 || alarm.First(l => l.Name == "TRIGGER") is not { } trigger)
        {
            return null;
        }

        if ((trigger.Params.TryGetValue("VALUE", out var kind) && !kind.Equals("DURATION", StringComparison.OrdinalIgnoreCase))
            || (trigger.Params.TryGetValue("RELATED", out var related) && !related.Equals("START", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (ReadDuration(trigger.Value) is not { } span || span > TimeSpan.Zero || -span > TimeSpan.FromMinutes(CalendarEventInput.MaxReminderMinutes))
        {
            return null;
        }

        return (int)Math.Ceiling(-span.TotalMinutes);
    }

    private static CalendarPerson Person(Line line, bool attendee)
    {
        var value = line.Value.Trim();
        var address = value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : string.Empty;
        if (address.Length > 320 || address.Any(char.IsControl) || address.Contains(' ', StringComparison.Ordinal) || !address.Contains('@', StringComparison.Ordinal))
        {
            address = string.Empty;
        }

        var name = line.Params.TryGetValue("CN", out var cn) ? Cut(cn.Trim(), 200) : string.Empty;
        string? part = null;
        if (attendee)
        {
            part = line.Params.TryGetValue("PARTSTAT", out var p) && p.Trim().ToUpperInvariant() is "NEEDS-ACTION" or "ACCEPTED" or "DECLINED" or "TENTATIVE" or "DELEGATED"
                ? p.Trim().ToUpperInvariant()
                : "NEEDS-ACTION";
        }

        return new CalendarPerson(address, name.Any(char.IsControl) ? string.Empty : name, part);
    }

    /// <summary>A time read from a line: the instant, whether it was a date, whether it was in UTC, and the zone it was written in.</summary>
    private sealed record Moment(DateTimeOffset Instant, bool AllDay, bool IsUtc, TimeZoneInfo? Zone);

    private static Moment? ReadMoment(Line line, TimeZoneInfo fallback)
    {
        var value = line.Value.Trim();
        var dateOnly = line.Params.TryGetValue("VALUE", out var kind) && kind.Equals("DATE", StringComparison.OrdinalIgnoreCase);
        if (dateOnly || value.Length == 8)
        {
            return DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? new Moment(new DateTimeOffset(day, TimeSpan.Zero), true, true, null)
                : null;
        }

        var utc = value.EndsWith('Z');
        var digits = utc ? value[..^1] : value;
        if (!DateTime.TryParseExact(digits, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }

        if (utc)
        {
            return new Moment(new DateTimeOffset(local, TimeSpan.Zero), false, true, null);
        }

        var zone = line.Params.TryGetValue("TZID", out var tzid) ? FindZone(tzid.Trim()) ?? fallback : fallback;
        return new Moment(ToInstant(local, zone), false, false, zone);
    }

    private static TimeSpan? ReadDuration(string value)
    {
        var text = value.Trim();
        var negative = false;
        if (text.StartsWith('-') || text.StartsWith('+'))
        {
            negative = text[0] == '-';
            text = text[1..];
        }

        if (!text.StartsWith('P'))
        {
            return null;
        }

        double total = 0;
        var number = 0L;
        var haveNumber = false;
        var time = false;
        foreach (var c in text[1..])
        {
            if (c == 'T')
            {
                time = true;
            }
            else if (char.IsAsciiDigit(c))
            {
                number = (number * 10) + (c - '0');
                haveNumber = true;
                if (number > 100_000)
                {
                    return null;
                }
            }
            else if (haveNumber)
            {
                total += c switch
                {
                    'W' when !time => number * 7 * 86400,
                    'D' when !time => number * 86400,
                    'H' when time => number * 3600,
                    'M' when time => number * 60,
                    'S' when time => number,
                    _ => double.NaN,
                };
                number = 0;
                haveNumber = false;
            }
            else
            {
                return null;
            }
        }

        return double.IsNaN(total) || haveNumber ? null : TimeSpan.FromSeconds(negative ? -total : total);
    }

    // ----- the repeat rule -----

    private static readonly string[] Days = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>The rule text with only the characters a rule can hold (so that a copy of it cannot carry another line).</summary>
    private static string CleanRule(string text) => new([.. text.Trim().Where(c => char.IsAsciiLetterOrDigit(c) || c is ';' or '=' or ',' or '-' or '+').Take(300)]);

    /// <summary>Reads a repeat rule; null if it is outside the part Vinette expands.</summary>
    public static RecurrenceRule? ParseRule(string text)
    {
        string? freq = null;
        var interval = 1;
        int? count = null;
        DateTimeOffset? until = null;
        var untilIsDate = false;
        var byDay = new List<(int, int)>();
        var byMonthDay = new List<int>();
        var byMonth = new List<int>();
        var weekStart = 1;
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                return null;
            }

            var key = pair[0].ToUpperInvariant();
            var value = pair[1].ToUpperInvariant();
            switch (key)
            {
                case "FREQ" when value is "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY":
                    freq = value;
                    break;
                case "INTERVAL" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i is >= 1 and <= 1000:
                    interval = i;
                    break;
                case "COUNT" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var c) && c is >= 1 and <= 100_000:
                    count = c;
                    break;
                case "UNTIL":
                    if (value.Length == 8 && DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    {
                        until = new DateTimeOffset(d, TimeSpan.Zero);
                        untilIsDate = true;
                    }
                    else if (DateTime.TryParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                    {
                        until = new DateTimeOffset(t, TimeSpan.Zero);
                    }
                    else
                    {
                        return null;
                    }

                    break;
                case "BYDAY":
                    foreach (var item in value.Split(','))
                    {
                        var day = item.Length < 2 ? -1 : Array.IndexOf(Days, item[^2..]);
                        if (day < 0)
                        {
                            return null;
                        }

                        var prefix = item[..^2];
                        var ordinal = 0;
                        if (prefix.Length > 0 && (!int.TryParse(prefix, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ordinal) || ordinal == 0 || Math.Abs(ordinal) > 5))
                        {
                            return null;
                        }

                        byDay.Add((day, ordinal));
                    }

                    break;
                case "BYMONTHDAY":
                    foreach (var item in value.Split(','))
                    {
                        if (!int.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var md) || md == 0 || Math.Abs(md) > 31)
                        {
                            return null;
                        }

                        byMonthDay.Add(md);
                    }

                    break;
                case "BYMONTH":
                    foreach (var item in value.Split(','))
                    {
                        if (!int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m is < 1 or > 12)
                        {
                            return null;
                        }

                        byMonth.Add(m);
                    }

                    break;
                case "WKST" when Array.IndexOf(Days, value) is var w and >= 0:
                    weekStart = w;
                    break;
                default:
                    return null; // hours, minutes, week numbers, year days, set positions, anything else: not expanded
            }
        }

        if (freq is null || (count is not null && until is not null))
        {
            return null;
        }

        // Rules that mean something other than what the expansion below does are not guessed at.
        var ordinals = byDay.Any(d => d.Item2 != 0);
        var supported = freq switch
        {
            "DAILY" => !ordinals && byMonthDay.Count == 0,
            "WEEKLY" => !ordinals && byMonthDay.Count == 0,
            "MONTHLY" => true,
            "YEARLY" => !ordinals || byMonth.Count > 0,
            _ => false,
        };
        return supported ? new RecurrenceRule(freq, interval, count, until, untilIsDate, [.. byDay], [.. byMonthDay.Distinct()], [.. byMonth.Distinct()], weekStart) : null;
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
            if (e.Recurrence is not { } rule || e.RecurrenceId is not null)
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

                var finish = start + length;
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

            IEnumerable<DateTime> period;
            try
            {
                period = rule.Frequency switch
                {
                    "DAILY" => DailyPeriod(first, rule, k),
                    "WEEKLY" => WeeklyPeriod(first, rule, k),
                    "MONTHLY" => MonthlyPeriod(first, rule, k),
                    _ => YearlyPeriod(first, rule, k),
                };
            }
            catch (ArgumentOutOfRangeException)
            {
                yield break; // past the year 9999
            }

            foreach (var day in period.Where(d => d >= first).Order())
            {
                yield return day;
            }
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

    // ----- writing -----

    /// <summary>The product that wrote a text.</summary>
    private const string ProductId = "-//Vinette//Calendar//EN";

    /// <summary>
    /// The iCalendar text of an event of the user's own calendar. With <paramref name="existing"/> (the text on the server) only what <see cref="CalendarEventInput"/>
    /// holds is replaced; alarms, attendees, categories and every other property stay, and the version number goes up by one.
    /// </summary>
    /// <param name="organizer">The address of the user: the organizer an event with guests is written with (VIN-266). Without it, the guests of the input are not written.</param>
    public static string Write(string uid, CalendarEventInput input, string? existing = null, DateTimeOffset? now = null, string? organizer = null)
    {
        var stamp = (now ?? DateTimeOffset.UtcNow).UtcDateTime;
        var own = OwnLines(input, stamp, uid);
        if (existing is not null && TryReplace(existing, input, own, organizer, out var replaced))
        {
            return replaced;
        }

        var sb = new StringBuilder();
        AppendLine(sb, "BEGIN:VCALENDAR");
        AppendLine(sb, "VERSION:2.0");
        AppendLine(sb, "PRODID:" + ProductId);
        AppendLine(sb, "BEGIN:VEVENT");
        foreach (var line in own)
        {
            AppendLine(sb, line);
        }

        var guests = new List<string>();
        ApplyGuests(guests, input, organizer);
        foreach (var line in guests)
        {
            AppendLine(sb, line);
        }

        AppendLine(sb, "END:VEVENT");
        AppendLine(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>The address a <c>mailto:</c> line (<c>ATTENDEE</c> or <c>ORGANIZER</c>) names; empty if it names none.</summary>
    private static string AddressOfLine(string line)
    {
        var at = line.IndexOf("mailto:", StringComparison.OrdinalIgnoreCase);
        return at < 0 ? string.Empty : line[(at + 7)..].Trim();
    }

    /// <summary>
    /// Puts the guests of <paramref name="input"/> into the lines of an event (the lines it keeps): the old <c>ATTENDEE</c> lines of the people who stay are kept as they are
    /// (their answers with them), the new ones are asked for an answer, the others go; the user is the organizer. Nothing is done if the input does not touch the guests, or the
    /// event has another organizer (it is not the user's to change).
    /// </summary>
    private static void ApplyGuests(List<string> kept, CalendarEventInput input, string? organizer)
    {
        if (input.Attendees is not { } guests || organizer is null)
        {
            return;
        }

        string? organizerLine = null;
        var oldGuests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var level = 0;
        foreach (var line in kept)
        {
            var name = NameOf(line);
            if (name == "BEGIN")
            {
                level++;
            }
            else if (name == "END")
            {
                level--;
            }
            else if (level == 0 && name == "ORGANIZER")
            {
                organizerLine ??= line;
            }
            else if (level == 0 && name == "ATTENDEE")
            {
                _ = oldGuests.TryAdd(AddressOfLine(line), line);
            }
        }

        if (organizerLine is not null && !AddressOfLine(organizerLine).Equals(organizer, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        level = 0;
        for (var i = 0; i < kept.Count; i++)
        {
            var name = NameOf(kept[i]);
            if (name == "BEGIN")
            {
                level++;
            }
            else if (name == "END")
            {
                level--;
            }
            else if (level == 0 && name is "ORGANIZER" or "ATTENDEE")
            {
                kept.RemoveAt(i--);
            }
        }

        if (guests.Count == 0)
        {
            return;
        }

        kept.Add(organizerLine ?? Person("ORGANIZER", new CalendarPerson(organizer, string.Empty, null), null));
        foreach (var address in guests)
        {
            kept.Add(oldGuests.TryGetValue(address, out var old) ? old : Person("ATTENDEE", new CalendarPerson(address, string.Empty, "NEEDS-ACTION"), "NEEDS-ACTION").Replace("ATTENDEE;", "ATTENDEE;RSVP=TRUE;", StringComparison.Ordinal));
        }
    }

    private static List<string> OwnLines(CalendarEventInput input, DateTime stamp, string uid)
    {
        var lines = new List<string>
        {
            "UID:" + Escape(uid),
            "DTSTAMP:" + Utc(stamp),
            "SEQUENCE:0",
            "SUMMARY:" + Escape(input.Summary.Trim()),
        };
        if (input.Description.Length > 0)
        {
            lines.Add("DESCRIPTION:" + Escape(input.Description));
        }

        if (input.Location.Length > 0)
        {
            lines.Add("LOCATION:" + Escape(input.Location.Trim()));
        }

        var repeats = input.Repeat is "daily" or "weekly" or "monthly" or "yearly";
        var series = repeats || input.Repeat == "keep";
        var zone = input.TimeZone is null ? null : FindZone(input.TimeZone);
        if (input.AllDay)
        {
            var start = input.Start.UtcDateTime.Date;
            var end = input.End.UtcDateTime.Date;
            if (end <= start)
            {
                end = start.AddDays(1);
            }

            lines.Add("DTSTART;VALUE=DATE:" + start.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            lines.Add("DTEND;VALUE=DATE:" + end.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        else if (series && zone is not null)
        {
            // A series is counted in a time zone: written in UTC it would move by an hour with the summer time.
            lines.Add("DTSTART;TZID=" + ZoneName(zone) + ":" + TimeZoneInfo.ConvertTime(input.Start, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            lines.Add("DTEND;TZID=" + ZoneName(zone) + ":" + TimeZoneInfo.ConvertTime(input.End, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
        }
        else
        {
            lines.Add("DTSTART:" + Utc(input.Start.UtcDateTime));
            lines.Add("DTEND:" + Utc(input.End.UtcDateTime));
        }

        if (repeats)
        {
            lines.Add("RRULE:FREQ=" + input.Repeat.ToUpperInvariant());
        }

        if (input.ReminderMinutes is >= 0 and var lead)
        {
            lines.AddRange(AlarmLines(lead));
        }

        return lines;
    }

    /// <summary>The <c>VALARM</c> of a reminder <paramref name="minutes"/> before the start. Its text says nothing of the event (it is the same for every one).</summary>
    internal static List<string> AlarmLines(int minutes) =>
        ["BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Reminder", "TRIGGER:" + Trigger(minutes), "END:VALARM"];

    /// <summary>A lead as an iCalendar duration before the start: whole weeks, days, hours or minutes, whichever is exact.</summary>
    internal static string Trigger(int minutes) =>
        minutes == 0 ? "-PT0S"
        : minutes % 10_080 == 0 ? $"-P{minutes / 10_080}W"
        : minutes % 1440 == 0 ? $"-P{minutes / 1440}D"
        : minutes % 60 == 0 ? $"-PT{minutes / 60}H"
        : $"-PT{minutes}M";

    /// <summary>Takes the first plain reminder (see <see cref="PlainReminder"/>) out of the lines of an event; the other alarms stay. True if there was one.</summary>
    private static bool RemovePlainAlarm(List<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Equals("BEGIN:VALARM", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var stop = i + 1;
            while (stop < lines.Count && !lines[stop].Equals("END:VALARM", StringComparison.OrdinalIgnoreCase))
            {
                stop++;
            }

            if (stop >= lines.Count)
            {
                return false;
            }

            if (PlainReminder(Lines(string.Join('\n', lines.Skip(i + 1).Take(stop - i - 1)))) is not null)
            {
                lines.RemoveRange(i, stop - i + 1);
                return true;
            }

            i = stop;
        }

        return false;
    }

    private static string Utc(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Puts the own lines into the master event of an existing text, keeping the rest. False if the text has no master event.</summary>
    private static bool TryReplace(string existing, CalendarEventInput input, List<string> own, string? organizer, out string result)
    {
        result = string.Empty;
        var lines = UnfoldedLines(existing);
        if (lines.Count < 2 || !lines[0].Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Find the master VEVENT: the first one without RECURRENCE-ID.
        int begin = -1, end = -1;
        for (var i = 0; i < lines.Count && end < 0; i++)
        {
            if (!lines[i].Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var j = i + 1;
            var depth = 1;
            var recurrence = false;
            for (; j < lines.Count; j++)
            {
                var name = NameOf(lines[j]);
                if (name == "BEGIN")
                {
                    depth++;
                }
                else if (name == "END" && --depth == 0)
                {
                    break;
                }
                else if (depth == 1 && name == "RECURRENCE-ID")
                {
                    recurrence = true;
                }
            }

            if (j >= lines.Count)
            {
                return false;
            }

            if (!recurrence)
            {
                begin = i;
                end = j;
            }

            i = j;
        }

        if (begin < 0)
        {
            return false;
        }

        var keepRule = input.Repeat == "keep";
        var replaced = new HashSet<string>(["UID", "DTSTAMP", "SEQUENCE", "SUMMARY", "DESCRIPTION", "LOCATION", "DTSTART", "DTEND", "DURATION", "LAST-MODIFIED"]);
        if (!keepRule)
        {
            _ = replaced.Add("RRULE");
            _ = replaced.Add("EXDATE");
            _ = replaced.Add("RDATE");
        }

        var oldSequence = 0;
        var kept = new List<string>();
        var level = 1;
        for (var i = begin + 1; i < end; i++)
        {
            var name = NameOf(lines[i]);
            if (name == "BEGIN")
            {
                level++;
            }
            else if (name == "END")
            {
                level--;
            }

            if (level == 1 && name == "SEQUENCE" && int.TryParse(lines[i][(lines[i].IndexOf(':', StringComparison.Ordinal) + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                oldSequence = n;
            }

            if (level == 1 && name != "BEGIN" && name != "END" && replaced.Contains(name))
            {
                continue;
            }

            kept.Add(lines[i]);
        }

        ApplyGuests(kept, input, organizer);

        // A reminder that was asked for replaces the first plain one; alarms of other kinds are not touched.
        if (input.ReminderMinutes is not null)
        {
            _ = RemovePlainAlarm(kept);
        }

        // The sequence number goes up with every change, so that other programs take the change for newer.
        var sequence = own.FindIndex(l => l.StartsWith("SEQUENCE:", StringComparison.Ordinal));
        own[sequence] = "SEQUENCE:" + (oldSequence + 1).ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        for (var i = 0; i <= begin; i++)
        {
            AppendLine(sb, lines[i]);
        }

        foreach (var line in own.Concat(kept))
        {
            AppendLine(sb, line);
        }

        for (var i = end; i < lines.Count; i++)
        {
            // The changed occurrences of a series that is no more a series mean nothing; those of a series that stays are kept.
            if (!keepRule && NameOf(lines[i]) == "BEGIN" && lines[i].EndsWith("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                var stop = i + 1;
                while (stop < lines.Count && !(NameOf(lines[stop]) == "END" && lines[stop].EndsWith("VEVENT", StringComparison.OrdinalIgnoreCase)))
                {
                    stop++;
                }

                if (lines.Skip(i).Take(stop - i).Any(l => NameOf(l) == "RECURRENCE-ID"))
                {
                    i = stop;
                    continue;
                }
            }

            AppendLine(sb, lines[i]);
        }

        result = sb.ToString();
        return true;
    }

    private static string NameOf(string line)
    {
        var end = line.IndexOfAny([':', ';']);
        return (end < 0 ? line : line[..end]).ToUpperInvariant();
    }

    /// <summary>
    /// The text of an invitation that was accepted (or answered otherwise) as an event of the user's calendar: the event as it came, the answer of the user in
    /// the list of attendees, without a method. The repeat rule, the organizer and the other attendees stay.
    /// </summary>
    public static string WriteInvited(CalendarEvent e, string myAddress, string partStat, DateTimeOffset? now = null)
    {
        var sb = new StringBuilder();
        AppendLine(sb, "BEGIN:VCALENDAR");
        AppendLine(sb, "VERSION:2.0");
        AppendLine(sb, "PRODID:" + ProductId);
        AppendLine(sb, "BEGIN:VEVENT");
        AppendLine(sb, "UID:" + Escape(e.Uid));
        AppendLine(sb, "DTSTAMP:" + Utc((now ?? DateTimeOffset.UtcNow).UtcDateTime));
        AppendLine(sb, "SEQUENCE:" + e.Sequence.ToString(CultureInfo.InvariantCulture));
        AppendLine(sb, "SUMMARY:" + Escape(e.Summary));
        if (e.Description.Length > 0)
        {
            AppendLine(sb, "DESCRIPTION:" + Escape(e.Description));
        }

        if (e.Location.Length > 0)
        {
            AppendLine(sb, "LOCATION:" + Escape(e.Location));
        }

        var zone = e.TimeZone is null ? null : FindZone(e.TimeZone);
        if (e.AllDay)
        {
            AppendLine(sb, "DTSTART;VALUE=DATE:" + e.Start.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            AppendLine(sb, "DTEND;VALUE=DATE:" + e.End.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        else if (zone is not null)
        {
            AppendLine(sb, "DTSTART;TZID=" + ZoneName(zone) + ":" + TimeZoneInfo.ConvertTime(e.Start, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            AppendLine(sb, "DTEND;TZID=" + ZoneName(zone) + ":" + TimeZoneInfo.ConvertTime(e.End, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
        }
        else
        {
            AppendLine(sb, "DTSTART:" + Utc(e.Start.UtcDateTime));
            AppendLine(sb, "DTEND:" + Utc(e.End.UtcDateTime));
        }

        if (e.RuleText is { Length: > 0 })
        {
            AppendLine(sb, "RRULE:" + e.RuleText);
        }

        foreach (var skipped in e.ExceptionDates.Take(MaxExceptionDates))
        {
            AppendLine(sb, e.AllDay ? "EXDATE;VALUE=DATE:" + skipped.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "EXDATE:" + Utc(skipped.UtcDateTime));
        }

        if (e.RecurrenceId is { } rid)
        {
            AppendLine(sb, e.AllDay ? "RECURRENCE-ID;VALUE=DATE:" + rid.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "RECURRENCE-ID:" + Utc(rid.UtcDateTime));
        }

        AppendLine(sb, "STATUS:" + e.Status);
        if (e.Organizer is { Address.Length: > 0 } organizer)
        {
            AppendLine(sb, Person("ORGANIZER", organizer, null));
        }

        var mine = false;
        foreach (var a in e.Attendees)
        {
            var itsMe = a.Address.Equals(myAddress, StringComparison.OrdinalIgnoreCase);
            mine |= itsMe;
            if (a.Address.Length > 0)
            {
                AppendLine(sb, Person("ATTENDEE", a, itsMe ? partStat : a.PartStat));
            }
        }

        if (!mine)
        {
            AppendLine(sb, Person("ATTENDEE", new CalendarPerson(myAddress, string.Empty, partStat), partStat));
        }

        AppendLine(sb, "END:VEVENT");
        AppendLine(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>The iTIP answer to an invitation (<c>METHOD:REPLY</c>, RFC 5546): the event's identity, the organizer, and the answer of the one who was invited.</summary>
    /// <param name="partStat"><c>ACCEPTED</c>, <c>DECLINED</c> or <c>TENTATIVE</c>.</param>
    public static string WriteReply(CalendarEvent e, string myAddress, string myName, string partStat, DateTimeOffset? now = null)
    {
        var sb = new StringBuilder();
        AppendLine(sb, "BEGIN:VCALENDAR");
        AppendLine(sb, "VERSION:2.0");
        AppendLine(sb, "PRODID:" + ProductId);
        AppendLine(sb, "METHOD:REPLY");
        AppendLine(sb, "BEGIN:VEVENT");
        AppendLine(sb, "UID:" + Escape(e.Uid));
        AppendLine(sb, "DTSTAMP:" + Utc((now ?? DateTimeOffset.UtcNow).UtcDateTime));
        AppendLine(sb, "SEQUENCE:" + e.Sequence.ToString(CultureInfo.InvariantCulture));
        if (e.RecurrenceId is { } rid)
        {
            AppendLine(sb, e.AllDay ? "RECURRENCE-ID;VALUE=DATE:" + rid.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "RECURRENCE-ID:" + Utc(rid.UtcDateTime));
        }

        AppendLine(sb, e.AllDay ? "DTSTART;VALUE=DATE:" + e.Start.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "DTSTART:" + Utc(e.Start.UtcDateTime));
        AppendLine(sb, "SUMMARY:" + Escape(e.Summary));
        if (e.Organizer is { Address.Length: > 0 } organizer)
        {
            AppendLine(sb, Person("ORGANIZER", organizer, null));
        }

        AppendLine(sb, Person("ATTENDEE", new CalendarPerson(myAddress, myName, partStat), partStat));
        AppendLine(sb, "END:VEVENT");
        AppendLine(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>
    /// The iTIP message of an organizer to the people invited (RFC 5546): <c>REQUEST</c> (an invitation, or a change of the meeting) or <c>CANCEL</c> (the meeting is called off). The event
    /// is the one as stored (the organizer and the attendees, the sequence number); <paramref name="to"/> are the people the message is for (all the attendees of a <c>REQUEST</c>
    /// are listed, so that everyone sees who is invited; a <c>CANCEL</c> names only those it is for). Alarms and everything else private to the organizer's calendar are left out.
    /// </summary>
    /// <param name="method"><c>REQUEST</c> or <c>CANCEL</c>.</param>
    public static string WriteNotice(CalendarEvent e, string method, IReadOnlyList<CalendarPerson> to, DateTimeOffset? now = null)
    {
        var sb = new StringBuilder();
        AppendLine(sb, "BEGIN:VCALENDAR");
        AppendLine(sb, "VERSION:2.0");
        AppendLine(sb, "PRODID:" + ProductId);
        AppendLine(sb, "METHOD:" + method);
        AppendLine(sb, "BEGIN:VEVENT");
        AppendLine(sb, "UID:" + Escape(e.Uid));
        AppendLine(sb, "DTSTAMP:" + Utc((now ?? DateTimeOffset.UtcNow).UtcDateTime));
        AppendLine(sb, "SEQUENCE:" + e.Sequence.ToString(CultureInfo.InvariantCulture));
        AppendLine(sb, "SUMMARY:" + Escape(e.Summary));
        if (e.Description.Length > 0)
        {
            AppendLine(sb, "DESCRIPTION:" + Escape(e.Description));
        }

        if (e.Location.Length > 0)
        {
            AppendLine(sb, "LOCATION:" + Escape(e.Location));
        }

        var zone = e.TimeZone is null ? null : FindZone(e.TimeZone);
        if (e.AllDay)
        {
            AppendLine(sb, "DTSTART;VALUE=DATE:" + e.Start.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
            AppendLine(sb, "DTEND;VALUE=DATE:" + e.End.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        else if (zone is not null && e.RuleText is { Length: > 0 })
        {
            AppendLine(sb, "DTSTART;TZID=" + ZoneName(zone) + ":" + TimeZoneInfo.ConvertTime(e.Start, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            AppendLine(sb, "DTEND;TZID=" + ZoneName(zone) + ":" + TimeZoneInfo.ConvertTime(e.End, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
        }
        else
        {
            AppendLine(sb, "DTSTART:" + Utc(e.Start.UtcDateTime));
            AppendLine(sb, "DTEND:" + Utc(e.End.UtcDateTime));
        }

        if (e.RuleText is { Length: > 0 })
        {
            AppendLine(sb, "RRULE:" + e.RuleText);
        }

        AppendLine(sb, "STATUS:" + (method == "CANCEL" ? "CANCELLED" : "CONFIRMED"));
        if (e.Organizer is { Address.Length: > 0 } organizer)
        {
            AppendLine(sb, Person("ORGANIZER", organizer, null));
        }

        foreach (var a in method == "CANCEL" ? to : e.Attendees)
        {
            if (a.Address.Length > 0)
            {
                AppendLine(sb, Person("ATTENDEE", a, a.PartStat ?? "NEEDS-ACTION"));
            }
        }

        AppendLine(sb, "END:VEVENT");
        AppendLine(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>
    /// The text of an event with the answer of one attendee taken in (the <c>PARTSTAT</c> of that person, wherever the event lists them); null if the text has no organizer
    /// equal to <paramref name="organizer"/>, or does not list <paramref name="attendee"/>, or already holds this answer.
    /// </summary>
    public static string? SetAttendeeAnswer(string existing, string organizer, string attendee, string partStat)
    {
        var lines = UnfoldedLines(existing);
        var organized = lines.Any(l => NameOf(l) == "ORGANIZER" && AddressOfLine(l).Equals(organizer, StringComparison.OrdinalIgnoreCase));
        if (!organized || partStat is not ("ACCEPTED" or "DECLINED" or "TENTATIVE"))
        {
            return null;
        }

        var changed = false;
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (NameOf(line) == "ATTENDEE" && AddressOfLine(line).Equals(attendee, StringComparison.OrdinalIgnoreCase))
            {
                var parsed = Lines(line).FirstOrDefault();
                var person = parsed is null ? new CalendarPerson(attendee, string.Empty, partStat) : Person(parsed, attendee: true);
                if (person.PartStat != partStat)
                {
                    AppendLine(sb, Person("ATTENDEE", person, partStat));
                    changed = true;
                    continue;
                }
            }

            AppendLine(sb, line);
        }

        return changed ? sb.ToString() : null;
    }

    private static string Person(string property, CalendarPerson person, string? partStat)
    {
        var sb = new StringBuilder(property);
        if (person.Name.Length > 0)
        {
            _ = sb.Append(";CN=\"").Append(new string([.. person.Name.Where(c => c != '"' && !char.IsControl(c))])).Append('"');
        }

        if (partStat is not null)
        {
            _ = sb.Append(";PARTSTAT=").Append(partStat);
        }

        return sb.Append(":mailto:").Append(new string([.. person.Address.Where(c => !char.IsControl(c) && c != ' ')])).ToString();
    }

    // ----- lines -----

    private static void AppendLine(StringBuilder sb, string line)
    {
        // Lines are folded at 75 octets (RFC 5545 3.1), never in the middle of a character.
        var bytes = 0;
        var chunk = new StringBuilder();
        Span<char> units = stackalloc char[2];
        foreach (var rune in line.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > 75)
            {
                _ = sb.Append(chunk).Append("\r\n ");
                _ = chunk.Clear();
                bytes = 1;
            }

            _ = chunk.Append(units[..rune.EncodeToUtf16(units)]);
            bytes += size;
        }

        _ = sb.Append(chunk).Append("\r\n");
    }

    /// <summary>Escapes a text value (RFC 5545 3.3.11): a line break in it cannot start another property.</summary>
    internal static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\n", StringComparison.Ordinal);

    internal static string Unescape(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                _ = sb.Append(text[i] is 'n' or 'N' ? '\n' : text[i]);
            }
            else
            {
                _ = sb.Append(text[i]);
            }
        }

        return sb.ToString();
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    private static List<string> UnfoldedLines(string text)
    {
        var lines = new List<string>();
        foreach (var piece in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (piece.Length > 0 && (piece[0] == ' ' || piece[0] == '\t') && lines.Count > 0)
            {
                lines[^1] += piece[1..];
            }
            else if (piece.Trim().Length > 0)
            {
                lines.Add(piece.TrimEnd());
            }

            if (lines.Count > MaxLines)
            {
                break;
            }
        }

        return lines;
    }

    private static List<Line> Lines(string text)
    {
        var result = new List<Line>();
        foreach (var raw in UnfoldedLines(text))
        {
            // The name and parameters end at the first colon outside quotes.
            var quoted = false;
            var colon = -1;
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '"')
                {
                    quoted = !quoted;
                }
                else if (raw[i] == ':' && !quoted)
                {
                    colon = i;
                    break;
                }
            }

            if (colon <= 0)
            {
                continue;
            }

            var head = raw[..colon];
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            var parts = SplitOutsideQuotes(head, ';');
            var name = parts[0].Trim().ToUpperInvariant();
            foreach (var part in parts.Skip(1))
            {
                var eq = part.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    parameters[part[..eq].Trim().ToUpperInvariant()] = part[(eq + 1)..].Trim().Trim('"');
                }
            }

            // A name with a group prefix (item1.EMAIL) is read without it.
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            result.Add(new Line(dot >= 0 ? name[(dot + 1)..] : name, parameters, raw[(colon + 1)..], raw));
        }

        return result;
    }

    private static List<string> SplitOutsideQuotes(string text, char separator)
    {
        var parts = new List<string>();
        var quoted = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else if (text[i] == separator && !quoted)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }
}
