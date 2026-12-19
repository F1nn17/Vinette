using Vinette.Core.Calendar;

namespace Vinette.Api.Calendar;

/// <summary>
/// VIN-258: the calendar reads the time zone of an event by its IANA name (<c>Europe/Moscow</c>) from the zone files of the machine. A host or an image
/// without them (a minimal container) would read every such event as UTC, so the start says so.
/// </summary>
public static partial class ZoneData
{
    /// <summary>A zone that has to be known wherever IANA data is installed.</summary>
    internal const string Probe = "Europe/Moscow";

    /// <summary>Whether the machine knows the IANA zones.</summary>
    public static bool IsInstalled() => ICalCodec.FindZone(Probe) is not null;

    /// <summary>Warns, once at the start, when the calendar is on and the zone data is not there.</summary>
    public static void WarnIfMissing(ILogger logger, bool calendarEnabled)
    {
        if (calendarEnabled && !IsInstalled())
        {
            Missing(logger);
        }
    }

    [LoggerMessage(EventId = 7101, Level = LogLevel.Warning, Message = "The time zone data of this machine (IANA, tzdata) is missing: calendar events in other time zones are read as UTC. Install tzdata or use the official image.")]
    private static partial void Missing(ILogger logger);
}
