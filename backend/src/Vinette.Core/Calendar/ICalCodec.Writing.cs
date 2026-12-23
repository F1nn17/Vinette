using System.Globalization;
using System.Text;

namespace Vinette.Core.Calendar;

/// <summary>Writing: events, guests and answers into the lines of a text, keeping what else a stored event holds.</summary>
public static partial class ICalCodec
{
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
                end = start == DateTime.MaxValue.Date ? start : start.AddDays(1);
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

        if (FindMaster(lines) is not var (begin, end))
        {
            return false;
        }

        var keepRule = input.Repeat == "keep";
        var (kept, oldSequence) = KeptLines(lines, begin, end, keepRule);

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
        AppendOthers(sb, lines, 0, begin + 1, keepRule);
        foreach (var line in own.Concat(kept))
        {
            AppendLine(sb, line);
        }

        AppendOthers(sb, lines, end, lines.Count, keepRule);
        result = sb.ToString();
        return true;
    }

    /// <summary>
    /// The first and last line of the master <c>VEVENT</c>: the first one without <c>RECURRENCE-ID</c>. Null if there is none, or an event before it is not
    /// closed.
    /// </summary>
    private static (int Begin, int End)? FindMaster(List<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (end, occurrence) = ScanEvent(lines, i);
            if (end >= lines.Count)
            {
                return null;
            }

            if (!occurrence)
            {
                return (i, end);
            }

            i = end;
        }

        return null;
    }

    /// <summary>Where the event that begins at <paramref name="begin"/> ends (the number of lines if it does not), and whether it is a changed occurrence.</summary>
    private static (int End, bool Occurrence) ScanEvent(List<string> lines, int begin)
    {
        var depth = 1;
        var occurrence = false;
        var j = begin + 1;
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
                occurrence = true;
            }
        }

        return (j, occurrence);
    }

    /// <summary>The lines of the master event that stay as they are, and its sequence number (0 if it has none).</summary>
    private static (List<string> Kept, int Sequence) KeptLines(List<string> lines, int begin, int end, bool keepRule)
    {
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

        return (kept, oldSequence);
    }

    /// <summary>
    /// The lines of a text around its master event. The changed occurrences of a series that is no more a series mean nothing and are left out, wherever they
    /// stand (before the series too: the order of events is free); those of a series that stays are kept.
    /// </summary>
    private static void AppendOthers(StringBuilder sb, List<string> lines, int from, int to, bool keepOccurrences)
    {
        for (var i = from; i < to; i++)
        {
            if (!keepOccurrences && NameOf(lines[i]) == "BEGIN" && lines[i].EndsWith("VEVENT", StringComparison.OrdinalIgnoreCase))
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
}
