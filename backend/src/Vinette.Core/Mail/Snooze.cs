namespace Vinette.Core.Mail;

/// <summary>What waking the postponed mail did (VIN-221).</summary>
/// <param name="Woken">Messages that came back to the inbox, unread, because their time had come.</param>
/// <param name="Reminded">Sent messages that nobody answered in time: a flagged, unread copy was put into the inbox.</param>
public sealed record WakeResult(int Woken, int Reminded);

/// <summary>The names of the things that postponing mail keeps on the mail server itself, so that any Vinette instance (and any restart) sees them.</summary>
public static class SnoozeNames
{
    /// <summary>The folder postponed messages wait in; made when the first message is postponed.</summary>
    public const string Folder = "Snoozed";

    /// <summary>The keyword (with the time as Unix seconds after the dash) that says when a postponed message comes back. "$" keeps it out of the labels.</summary>
    public const string WakePrefix = "$VinetteWake-";

    /// <summary>The keyword (with the time after the dash) on a sent message whose answer is awaited; <see cref="RemindMark"/> is on it too, to find it.</summary>
    public const string RemindPrefix = "$VinetteRemind-";

    /// <summary>The fixed keyword every awaited sent message has, because a mail server cannot search for the beginning of a keyword.</summary>
    public const string RemindMark = "$VinetteRemind";

    /// <summary>How far ahead a message can be postponed or an answer awaited.</summary>
    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(366);

    public static string WakeKeyword(DateTimeOffset at) => WakePrefix + at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string RemindKeyword(DateTimeOffset at) => RemindPrefix + at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The time in a keyword of the given prefix; null if the keyword is not of that kind or the time is not a number.</summary>
    public static DateTimeOffset? TimeOf(string keyword, string prefix) =>
        keyword.StartsWith(prefix, StringComparison.Ordinal)
        && long.TryParse(keyword.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
        && seconds is > 0 and < 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}
