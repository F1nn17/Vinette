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
    public static CalendarFile? Parse(string text, TimeZoneInfo? defaultZone = null)
    {
        if (text.Length is 0 or > MaxTextLength)
        {
            return null;
        }

        var lines = Lines(text);
        if (lines.Count < 2 || lines[0].Name != "BEGIN" || !lines[0].Value.Equals("VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var reader = new CalendarReader(defaultZone ?? TimeZoneInfo.Utc);
        foreach (var line in lines)
        {
            if (line.Name == "BEGIN")
            {
                reader.Begin(line);
            }
            else if (line.Name != "END")
            {
                reader.Property(line);
            }
            else if (!reader.End(line))
            {
                break;
            }
        }

        return reader.File();
    }

    /// <summary>Where <see cref="Parse"/> is in the text: the events read so far, and the event and the alarm that are open.</summary>
    private sealed class CalendarReader(TimeZoneInfo zone)
    {
        private readonly List<CalendarEvent> events = [];
        private string? method;
        private int depth;
        private List<Line>? current;
        private List<List<Line>> alarms = [];
        private List<Line>? alarm;

        public void Begin(Line line)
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
        }

        /// <summary>Closes what the line ends; false when the calendar itself is closed.</summary>
        public bool End(Line line)
        {
            if (depth == 3 && alarm is not null && line.Value.Equals("VALARM", StringComparison.OrdinalIgnoreCase))
            {
                EndAlarm(alarm);
            }

            if (depth == 2 && current is not null && line.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                EndEvent(current);
            }

            depth--;
            return depth > 0;
        }

        public void Property(Line line)
        {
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

        public CalendarFile? File() => events.Count == 0 ? null : new CalendarFile(method is { Length: <= 20 } ? method : null, events);

        private void EndAlarm(List<Line> ended)
        {
            if (alarms.Count < MaxAlarms)
            {
                alarms.Add(ended);
            }

            alarm = null;
        }

        private void EndEvent(List<Line> ended)
        {
            if (events.Count < MaxEvents && BuildEvent(ended, zone, alarms) is { } built)
            {
                events.Add(built);
            }

            current = null;
        }
    }

    private static CalendarEvent? BuildEvent(List<Line> lines, TimeZoneInfo fallback, List<List<Line>> alarms)
    {
        var read = new EventLines();
        foreach (var line in lines)
        {
            read.Take(line);
        }

        var uid = read.Uid;
        if (string.IsNullOrEmpty(uid) || uid.Length > 500 || read.Start is null || ReadMoment(read.Start, fallback) is not { } first)
        {
            return null;
        }

        var startInstant = first.Instant;
        var endInstant = EndInstant(read, first.AllDay, startInstant, fallback);

        RecurrenceRule? recurrence = null;
        var unsupported = false;
        string? ruleText = null;
        if (read.Rule is not null)
        {
            ruleText = CleanRule(read.Rule.Value);
            recurrence = ParseRule(ruleText);
            unsupported = recurrence is null;
        }

        int? reminder = alarms.Select(PlainReminder).FirstOrDefault(m => m is not null);
        var skipped = ExceptionInstants(read.ExceptionLines, fallback);
        DateTimeOffset? recurrenceInstant = read.RecurrenceId is not null && ReadMoment(read.RecurrenceId, fallback) is { } rid ? rid.Instant : null;
        return new CalendarEvent(
            uid,
            read.Sequence,
            read.Summary,
            read.Description,
            read.Location,
            startInstant,
            endInstant,
            first.AllDay,
            first.AllDay || first.IsUtc ? null : ZoneName(first.Zone!),
            recurrence,
            unsupported,
            ruleText,
            skipped,
            recurrenceInstant,
            read.Status,
            read.Organizer is null ? null : Person(read.Organizer, attendee: false),
            [.. read.Attendees.Select(a => Person(a, attendee: true))],
            reminder,
            alarms.Count > (reminder is null ? 0 : 1));
    }

    /// <summary>The lines of one event sorted by property: of most the first one counts, of the texts, the status and the sequence number the last one.</summary>
    private sealed class EventLines
    {
        public string? Uid { get; private set; }

        public string Summary { get; private set; } = string.Empty;

        public string Description { get; private set; } = string.Empty;

        public string Location { get; private set; } = string.Empty;

        public string Status { get; private set; } = "CONFIRMED";

        public int Sequence { get; private set; }

        public Line? Start { get; private set; }

        public Line? End { get; private set; }

        public Line? Duration { get; private set; }

        public Line? Rule { get; private set; }

        public Line? RecurrenceId { get; private set; }

        public Line? Organizer { get; private set; }

        public List<Line> ExceptionLines { get; } = [];

        public List<Line> Attendees { get; } = [];

        public void Take(Line line)
        {
            if (!TakeValue(line))
            {
                TakeLine(line);
            }
        }

        /// <summary>A property read from its value alone; false if the line is not one.</summary>
        private bool TakeValue(Line line)
        {
            switch (line.Name)
            {
                case "UID":
                    Uid ??= Unescape(line.Value).Trim();
                    return true;
                case "SUMMARY":
                    Summary = Cut(Unescape(line.Value).Trim(), CalendarEventInput.MaxSummary);
                    return true;
                case "DESCRIPTION":
                    Description = Cut(Unescape(line.Value), CalendarEventInput.MaxDescription);
                    return true;
                case "LOCATION":
                    Location = Cut(Unescape(line.Value).Trim(), CalendarEventInput.MaxLocation);
                    return true;
                case "STATUS":
                    if (line.Value.Trim().ToUpperInvariant() is "CONFIRMED" or "TENTATIVE" or "CANCELLED")
                    {
                        Status = line.Value.Trim().ToUpperInvariant();
                    }

                    return true;
                case "SEQUENCE" when int.TryParse(line.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n):
                    Sequence = n;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>A property kept as the line it is, to be read with its parameters.</summary>
        private void TakeLine(Line line)
        {
            switch (line.Name)
            {
                case "DTSTART":
                    Start ??= line;
                    break;
                case "DTEND":
                    End ??= line;
                    break;
                case "DURATION":
                    Duration ??= line;
                    break;
                case "RRULE":
                    Rule ??= line;
                    break;
                case "RECURRENCE-ID":
                    RecurrenceId ??= line;
                    break;
                case "EXDATE":
                    ExceptionLines.Add(line);
                    break;
                case "ORGANIZER":
                    Organizer ??= line;
                    break;
                case "ATTENDEE" when Attendees.Count < MaxAttendees:
                    Attendees.Add(line);
                    break;
            }
        }
    }

    /// <summary>The end of an event: its <c>DTEND</c> if that is not before the start, else the start plus its <c>DURATION</c>, else a day or nothing; a whole day is at least a day.</summary>
    private static DateTimeOffset EndInstant(EventLines read, bool allDay, DateTimeOffset start, TimeZoneInfo fallback)
    {
        DateTimeOffset end;
        if (read.End is not null && ReadMoment(read.End, fallback) is { } last && last.Instant >= start)
        {
            end = last.Instant;
        }
        else if (read.Duration is not null && ReadDuration(read.Duration.Value) is { } span && span >= TimeSpan.Zero)
        {
            end = Later(start, span);
        }
        else
        {
            end = allDay ? Later(start, TimeSpan.FromDays(1)) : start;
        }

        return allDay && end <= start ? Later(start, TimeSpan.FromDays(1)) : end;
    }

    private static List<DateTimeOffset> ExceptionInstants(List<Line> lines, TimeZoneInfo fallback)
    {
        var skipped = new List<DateTimeOffset>();
        foreach (var line in lines)
        {
            foreach (var piece in line.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (skipped.Count < MaxExceptionDates && ReadMoment(line with { Value = piece }, fallback) is { } moment)
                {
                    skipped.Add(moment.Instant);
                }
            }
        }

        return skipped;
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
