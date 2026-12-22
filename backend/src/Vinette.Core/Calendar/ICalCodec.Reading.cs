using System.Globalization;

namespace Vinette.Core.Calendar;

/// <summary>Reading: an event, a person, a moment and a duration out of the lines of a text.</summary>
public static partial class ICalCodec
{
    // ----- reading -----

    /// <summary>
    /// Reads an iCalendar text; null if it is not one or holds no event. A time without a zone (a "floating" time) is taken in <paramref name="defaultZone"/> (UTC if
    /// none); a zone this machine does not know is treated the same way. Events without a <c>UID</c> or a start are left out.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1502", Justification = "Complexity 33 when the limit of 25 was introduced (VIN-316).")]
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

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1502", Justification = "Complexity 41 when the limit of 25 was introduced (VIN-316).")]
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
            endInstant = Later(startInstant, span);
        }
        else
        {
            endInstant = first.AllDay ? Later(startInstant, TimeSpan.FromDays(1)) : startInstant;
        }

        if (first.AllDay && endInstant <= startInstant)
        {
            endInstant = Later(startInstant, TimeSpan.FromDays(1));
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

        // A length of more than the calendar holds is no length (and would not fit a TimeSpan).
        return double.IsNaN(total) || haveNumber || total > DateTime.MaxValue.Ticks / TimeSpan.TicksPerSecond ? null : TimeSpan.FromSeconds(negative ? -total : total);
    }
}
