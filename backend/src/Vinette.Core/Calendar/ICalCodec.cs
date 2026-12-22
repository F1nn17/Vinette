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

        // In the first and last hours of the calendar the instant in UTC would fall outside it: it stays at the edge (a stranger can write any year).
        return new DateTimeOffset(Math.Clamp(unspecified.Ticks - offset.Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), TimeSpan.Zero);
    }

    /// <summary><paramref name="at"/> and a length (zero or more) after it; the last moment there is when that is past the end of the calendar.</summary>
    private static DateTimeOffset Later(DateTimeOffset at, TimeSpan length) => length > DateTimeOffset.MaxValue - at ? DateTimeOffset.MaxValue : at + length;
}
