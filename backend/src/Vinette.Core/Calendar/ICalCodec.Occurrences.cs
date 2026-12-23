using System.Globalization;
using System.Text;

namespace Vinette.Core.Calendar;

/// <summary>How far a change of a repeating event reaches (VIN-262).</summary>
public enum OccurrenceScope
{
    /// <summary>The whole series.</summary>
    All,

    /// <summary>Only the one occurrence: it becomes (or stays) a changed occurrence of the series, or is left out of it.</summary>
    This,

    /// <summary>This occurrence and all the later ones: the series ends before it and, for a change, a new series starts with it.</summary>
    Following,
}

/// <summary>What a change of "this and the following" makes: the old series, cut short, and the new one.</summary>
/// <param name="OldText">The text of the event as it is after the cut.</param>
/// <param name="NewText">The text of the new series that starts at the occurrence.</param>
public sealed record SplitSeries(string OldText, string NewText);

public static partial class ICalCodec
{
    /// <summary>The farthest after the start of a series an occurrence may be asked for (a bound on the work one request can make).</summary>
    private static readonly TimeSpan FarthestOccurrence = TimeSpan.FromDays(366 * 50);

    /// <summary>A piece of a text: one event, or the lines around and between events (the calendar's own lines, time zones).</summary>
    private sealed class Part(bool isEvent, List<string> lines)
    {
        public bool IsEvent { get; } = isEvent;

        public List<string> Lines { get; } = lines;
    }

    private static List<Part>? Parts(string text)
    {
        var lines = UnfoldedLines(text);
        if (lines.Count < 2 || !lines[0].Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = new List<Part> { new(false, [lines[0]]) };
        for (var i = 1; i < lines.Count; i++)
        {
            if (NameOf(lines[i]) != "BEGIN")
            {
                parts.Add(new Part(false, [lines[i]]));
                continue;
            }

            var depth = 0;
            var block = new List<string>();
            for (; i < lines.Count; i++)
            {
                block.Add(lines[i]);
                var name = NameOf(lines[i]);
                if (name == "BEGIN")
                {
                    depth++;
                }
                else if (name == "END" && --depth == 0)
                {
                    break;
                }
            }

            if (depth != 0)
            {
                return null;
            }

            parts.Add(new Part(block[0].EndsWith(":VEVENT", StringComparison.OrdinalIgnoreCase), block));
        }

        return parts;
    }

    private static string Join(List<Part> parts)
    {
        var sb = new StringBuilder();
        foreach (var line in parts.SelectMany(p => p.Lines))
        {
            AppendLine(sb, line);
        }

        return sb.ToString();
    }

    /// <summary>The lines of an event that are its own (not those of an alarm inside it): their positions and names, <c>BEGIN</c> for the start of an inner component.</summary>
    private static List<(int Index, string Name)> Top(List<string> ev)
    {
        var result = new List<(int, string)>();
        var level = 1;
        for (var i = 1; i < ev.Count - 1; i++)
        {
            var name = NameOf(ev[i]);
            if (name == "BEGIN")
            {
                if (level == 1)
                {
                    result.Add((i, name));
                }

                level++;
            }
            else if (name == "END")
            {
                level--;
            }
            else if (level == 1)
            {
                result.Add((i, name));
            }
        }

        return result;
    }

    private static string? TopLine(List<string> ev, string name) =>
        Top(ev).Where(t => t.Name == name).Select(t => ev[t.Index]).FirstOrDefault();

    private static bool IsOverride(List<string> ev) => Top(ev).Any(t => t.Name == "RECURRENCE-ID");

    private static int MasterIndex(List<Part> parts) => parts.FindIndex(p => p.IsEvent && !IsOverride(p.Lines));

    private static DateTimeOffset? RecurrenceIdOf(List<string> ev, TimeZoneInfo zone) =>
        TopLine(ev, "RECURRENCE-ID") is { } raw && Lines(raw).FirstOrDefault() is { } line && ReadMoment(line, zone) is { } moment ? moment.Instant : null;

    private static CalendarEvent? MasterOf(string text, TimeZoneInfo zone) =>
        Parse(text, zone)?.Events.FirstOrDefault(e => e.RecurrenceId is null);

    /// <summary>Whether <paramref name="at"/> is a time the series really has (not one it leaves out, not one it never reaches).</summary>
    private static bool IsInstance(CalendarEvent master, DateTimeOffset at) =>
        master.Recurrence is not null
        && at >= master.Start
        && at - master.Start <= FarthestOccurrence
        && Expand([master with { RecurrenceId = null }], at, Later(at, TimeSpan.FromSeconds(1)), 5).Any(o => o.Start == at);

    /// <summary>A line <paramref name="property"/> with the time <paramref name="instant"/> written in the form the line <paramref name="like"/> (a <c>DTSTART</c>) is: a date, a time in its zone, or UTC.</summary>
    private static string TimeLike(string property, string like, DateTimeOffset instant, TimeZoneInfo fallback)
    {
        var line = Lines(like).First();
        var dateOnly = (line.Params.TryGetValue("VALUE", out var kind) && kind.Equals("DATE", StringComparison.OrdinalIgnoreCase)) || line.Value.Trim().Length == 8;
        if (dateOnly)
        {
            return property + ";VALUE=DATE:" + instant.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        if (line.Value.Trim().EndsWith('Z'))
        {
            return property + ":" + Utc(instant.UtcDateTime);
        }

        var zone = line.Params.TryGetValue("TZID", out var tzid) ? FindZone(tzid.Trim()) ?? fallback : fallback;
        var local = TimeZoneInfo.ConvertTime(instant, zone).DateTime.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        if (line.Params.ContainsKey("TZID"))
        {
            // The name goes back as it was, if it is plain; otherwise as this machine knows it.
            var name = tzid!.Trim();
            return property + ";TZID=" + (name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+' or '.') ? name : ZoneName(zone)) + ":" + local;
        }

        return property + ":" + local;
    }

    private static void SetSequence(List<string> ev, int? to = null)
    {
        var at = Top(ev).FirstOrDefault(t => t.Name == "SEQUENCE");
        var old = at.Name is null ? 0 : int.TryParse(ev[at.Index][(ev[at.Index].IndexOf(':', StringComparison.Ordinal) + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var line = "SEQUENCE:" + (to ?? old + 1).ToString(CultureInfo.InvariantCulture);
        if (at.Name is null)
        {
            ev.Insert(1, line);
        }
        else
        {
            ev[at.Index] = line;
        }
    }

    private static void RemoveTop(List<string> ev, params string[] names)
    {
        var drop = new HashSet<string>(names);
        var gone = new List<int>();
        var level = 1;
        for (var i = 1; i < ev.Count - 1; i++)
        {
            var name = NameOf(ev[i]);
            if (name == "BEGIN")
            {
                level++;
                continue;
            }

            if (name == "END")
            {
                level--;
                continue;
            }

            if (level == 1 && drop.Contains(name))
            {
                gone.Add(i);
            }
        }

        for (var i = gone.Count - 1; i >= 0; i--)
        {
            ev.RemoveAt(gone[i]);
        }
    }

    /// <summary>The event as it is at one occurrence of a series: the changed occurrence if there is one, otherwise the series at that time. Null if the text has no series or no such occurrence.</summary>
    public static CalendarEvent? OccurrenceView(string existing, DateTimeOffset at, TimeZoneInfo zone)
    {
        if (Parse(existing, zone) is not { } file || file.Events.FirstOrDefault(e => e.RecurrenceId is null) is not { } master || !IsInstance(master, at))
        {
            return null;
        }

        // The series' own rule goes with the view so that "this and the following" starts a series that repeats the same way.
        return file.Events.FirstOrDefault(e => e.RecurrenceId == at) is { } changed
            ? changed with { Recurrence = master.Recurrence, RuleText = master.RuleText, RepeatsUnsupported = master.RepeatsUnsupported }
            : master with { Start = at, End = Later(at, master.End - master.Start), RecurrenceId = at, ExceptionDates = [] };
    }

    /// <summary>
    /// Changes one occurrence of a series: adds or replaces a changed occurrence (<c>RECURRENCE-ID</c>) holding the title, place, description and times of <paramref name="input"/>
    /// (the rest of the series' event — people, alarms — is copied into it; a reminder in the input changes its plain alarm). Null if the text holds no series, the time is not
    /// one of its times, or the input is a whole-day event where the series is timed (or the other way round).
    /// </summary>
    public static string? ChangeOccurrence(string existing, DateTimeOffset at, CalendarEventInput input, TimeZoneInfo zone, DateTimeOffset? now = null)
    {
        if (Parts(existing) is not { } parts || MasterIndex(parts) is var m && m < 0 || MasterOf(existing, zone) is not { } master || !IsInstance(master, at) || master.AllDay != input.AllDay)
        {
            return null;
        }

        var masterLines = parts[m].Lines;
        var like = TopLine(masterLines, "DTSTART");
        if (like is null)
        {
            return null;
        }

        var existingAt = parts.FindIndex(p => p.IsEvent && IsOverride(p.Lines) && RecurrenceIdOf(p.Lines, zone) == at);
        var basis = existingAt >= 0 ? parts[existingAt].Lines : masterLines;

        var own = OccurrenceLines(master.Uid, basis, like, at, input, zone, now);

        // What the series' event holds besides: copied from the series, or kept from the changed occurrence that is there.
        var rest = BesidesOwnLines(basis);
        if (input.ReminderMinutes is not null)
        {
            _ = RemovePlainAlarm(rest);
            if (input.ReminderMinutes >= 0)
            {
                own.AddRange(AlarmLines(input.ReminderMinutes.Value));
            }
        }

        var made = new List<string> { "BEGIN:VEVENT" };
        made.AddRange(own);
        made.AddRange(rest);
        made.Add("END:VEVENT");
        if (existingAt >= 0)
        {
            parts[existingAt] = new Part(true, made);
        }
        else
        {
            // Right after the series, so that the text reads in order.
            parts.Insert(m + 1, new Part(true, made));
        }

        return Join(parts);
    }

    /// <summary>The lines of a changed occurrence that are its own: who and when, the texts and the times of <paramref name="input"/>; the sequence number is one above that of <paramref name="basis"/>.</summary>
    private static List<string> OccurrenceLines(string uid, List<string> basis, string like, DateTimeOffset at, CalendarEventInput input, TimeZoneInfo zone, DateTimeOffset? now)
    {
        var oldSequence = 0;
        if (TopLine(basis, "SEQUENCE") is { } sequenceLine && int.TryParse(sequenceLine[(sequenceLine.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            oldSequence = n;
        }

        var own = new List<string>
        {
            "UID:" + Escape(uid),
            "DTSTAMP:" + Utc((now ?? DateTimeOffset.UtcNow).UtcDateTime),
            "SEQUENCE:" + (oldSequence + 1).ToString(CultureInfo.InvariantCulture),
            TimeLike("RECURRENCE-ID", like, at, zone),
            "SUMMARY:" + Escape(input.Summary.Trim()),
        };
        if (input.Description.Length > 0)
        {
            own.Add("DESCRIPTION:" + Escape(input.Description));
        }

        if (input.Location.Length > 0)
        {
            own.Add("LOCATION:" + Escape(input.Location.Trim()));
        }

        var (start, end) = OccurrenceTimes(input);
        own.Add(TimeLike("DTSTART", like, start, zone));
        own.Add(TimeLike("DTEND", like, end, zone));
        return own;
    }

    /// <summary>The start and end of the input; of a whole-day one, midnights (UTC) with at least a day between them.</summary>
    private static (DateTimeOffset Start, DateTimeOffset End) OccurrenceTimes(CalendarEventInput input)
    {
        if (!input.AllDay)
        {
            return (input.Start, input.End);
        }

        var start = new DateTimeOffset(input.Start.UtcDateTime.Date, TimeSpan.Zero);
        var end = new DateTimeOffset(input.End.UtcDateTime.Date, TimeSpan.Zero);
        return (start, end <= start ? Later(start, TimeSpan.FromDays(1)) : end);
    }

    /// <summary>The lines of an event, without its <c>BEGIN</c> and <c>END</c>, that a changed occurrence takes over: all but the properties it writes itself or must not have; the blocks inside are kept whole.</summary>
    private static List<string> BesidesOwnLines(List<string> basis)
    {
        var rest = new List<string>();
        var skip = new HashSet<string> { "UID", "DTSTAMP", "SEQUENCE", "RECURRENCE-ID", "SUMMARY", "DESCRIPTION", "LOCATION", "DTSTART", "DTEND", "DURATION", "LAST-MODIFIED", "RRULE", "EXDATE", "RDATE", "RANGE" };
        var level = 1;
        for (var i = 1; i < basis.Count - 1; i++)
        {
            var name = NameOf(basis[i]);
            if (name == "BEGIN")
            {
                level++;
                rest.Add(basis[i]);
            }
            else if (name == "END")
            {
                level--;
                rest.Add(basis[i]);
            }
            else if (level > 1 || !skip.Contains(name))
            {
                rest.Add(basis[i]);
            }
        }

        return rest;
    }

    /// <summary>
    /// Leaves one occurrence out of a series: an <c>EXDATE</c> on the series, and the changed occurrence of that time (if there is one) taken away. Null if the text holds no
    /// series or the time is not one of its times.
    /// </summary>
    public static string? RemoveOccurrence(string existing, DateTimeOffset at, TimeZoneInfo zone)
    {
        if (Parts(existing) is not { } parts || MasterIndex(parts) is var m && m < 0 || MasterOf(existing, zone) is not { } master || !IsInstance(master, at))
        {
            return null;
        }

        var lines = parts[m].Lines;
        if (TopLine(lines, "DTSTART") is not { } like)
        {
            return null;
        }

        lines.Insert(lines.Count - 1, TimeLike("EXDATE", like, at, zone));
        SetSequence(lines);
        parts.RemoveAll(p => p.IsEvent && IsOverride(p.Lines) && RecurrenceIdOf(p.Lines, zone) == at);
        return Join(parts);
    }

    /// <summary>Ends a series before <paramref name="at"/> (its rule gets an <c>UNTIL</c> a second before; a <c>COUNT</c> is replaced by it) and takes away what it had from that time on.</summary>
    private static bool EndSeries(List<Part> parts, int m, CalendarEvent master, DateTimeOffset at, TimeZoneInfo zone)
    {
        var lines = parts[m].Lines;
        if (Top(lines).FirstOrDefault(t => t.Name == "RRULE") is not { Name: not null } rule)
        {
            return false;
        }

        var pieces = CleanRule(lines[rule.Index][(lines[rule.Index].IndexOf(':', StringComparison.Ordinal) + 1)..]).Split(';', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith("COUNT=", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase)).ToList();
        pieces.Add(master.AllDay
            ? "UNTIL=" + at.UtcDateTime.AddDays(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture)
            : "UNTIL=" + Utc(at.UtcDateTime.AddSeconds(-1)));
        lines[rule.Index] = "RRULE:" + string.Join(';', pieces);

        // Left-out times from `at` on mean nothing now.
        var gone = new List<int>();
        foreach (var (index, name) in Top(lines))
        {
            if (name == "EXDATE" && Lines(lines[index]).FirstOrDefault() is { } line)
            {
                var kept = line.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(piece => ReadMoment(line with { Value = piece }, zone) is not { } moment || moment.Instant < at).ToList();
                if (kept.Count == 0)
                {
                    gone.Add(index);
                }
                else
                {
                    var colon = lines[index].IndexOf(':', StringComparison.Ordinal);
                    lines[index] = lines[index][..(colon + 1)] + string.Join(',', kept);
                }
            }
        }

        for (var i = gone.Count - 1; i >= 0; i--)
        {
            lines.RemoveAt(gone[i]);
        }

        SetSequence(lines);
        parts.RemoveAll(p => p.IsEvent && IsOverride(p.Lines) && RecurrenceIdOf(p.Lines, zone) is { } rid && rid >= at);
        return true;
    }

    /// <summary>
    /// Ends a series before one of its times, so that this and all the later occurrences are gone. Null if the text holds no series or the time is not one of its times. The
    /// caller deletes the whole event instead when <paramref name="at"/> is the first time (nothing would be left).
    /// </summary>
    public static string? EndSeriesBefore(string existing, DateTimeOffset at, TimeZoneInfo zone)
    {
        if (Parts(existing) is not { } parts || MasterIndex(parts) is var m && m < 0 || MasterOf(existing, zone) is not { } master || !IsInstance(master, at) || !EndSeries(parts, m, master, at, zone))
        {
            return null;
        }

        return Join(parts);
    }

    /// <summary>
    /// Changes this occurrence and the ones after it: the series ends before <paramref name="at"/> and a new series (a new event with <paramref name="newUid"/>) starts with the
    /// values of <paramref name="input"/>; what the old one held (people, alarms, other properties) goes along, the changed and left-out occurrences from that time do not.
    /// A <c>COUNT</c> of the series carries over as what is left of it. Null if the text holds no series or the time is not one of its times.
    /// </summary>
    public static SplitSeries? SplitFrom(string existing, DateTimeOffset at, CalendarEventInput input, string newUid, TimeZoneInfo zone, DateTimeOffset? now = null)
    {
        if (Parts(existing) is not { } oldParts || MasterIndex(oldParts) is var m && m < 0 || MasterOf(existing, zone) is not { } master || !IsInstance(master, at) || master.AllDay != input.AllDay)
        {
            return null;
        }

        // The new series is made from a copy of the whole event: its own identity, no changed or left-out times, a count of what remains.
        var copy = Parts(existing)!;
        copy.RemoveAll(p => p.IsEvent && IsOverride(p.Lines));
        var lines = copy[MasterIndex(copy)].Lines;
        RemoveTop(lines, "EXDATE", "RECURRENCE-ID");
        if (Top(lines).FirstOrDefault(t => t.Name == "UID") is { Name: not null } uid)
        {
            lines[uid.Index] = "UID:" + Escape(newUid);
        }

        SetSequence(lines, 0);
        if (master.Recurrence?.Count is { } count && Top(lines).FirstOrDefault(t => t.Name == "RRULE") is { Name: not null } rule)
        {
            var before = Expand([master with { ExceptionDates = [], RecurrenceId = null }], master.Start, at, 100_001).Count;
            var left = Math.Max(1, count - before);
            var colon = lines[rule.Index].IndexOf(':', StringComparison.Ordinal);
            var pieces = CleanRule(lines[rule.Index][(colon + 1)..]).Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.StartsWith("COUNT=", StringComparison.OrdinalIgnoreCase) ? "COUNT=" + left.ToString(CultureInfo.InvariantCulture) : p);
            lines[rule.Index] = "RRULE:" + string.Join(';', pieces);
        }

        var made = Write(newUid, input, Join(copy), now);

        var oldParts2 = Parts(existing)!;
        return EndSeries(oldParts2, MasterIndex(oldParts2), master, at, zone) ? new SplitSeries(Join(oldParts2), made) : null;
    }
}
