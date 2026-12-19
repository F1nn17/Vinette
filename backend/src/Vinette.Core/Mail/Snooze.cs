namespace Vinette.Core.Mail;

/// <summary>What a postponed time belongs to (VNT-22).</summary>
public enum SnoozeKind
{
    /// <summary>A message in the folder <see cref="SnoozeNames.Folder"/> that comes back to the inbox.</summary>
    Wake,

    /// <summary>A sent message whose answer is awaited.</summary>
    Remind,
}

/// <summary>
/// When a postponed message comes back, or an answer to a sent message is awaited (VNT-22). The time is kept apart from the mail server (in the user's
/// settings document), not in the name of a keyword: a keyword for every time would fill the keyword vocabulary of the folder, which some servers limit.
/// </summary>
/// <param name="Kind">What the time is for.</param>
/// <param name="Folder">The folder the message is in (<see cref="SnoozeNames.Folder"/> for <see cref="SnoozeKind.Wake"/>, the sent folder for <see cref="SnoozeKind.Remind"/>).</param>
/// <param name="MessageId">The Message-ID header of the message (without angle brackets): the one thing that is the same before and after a move.</param>
/// <param name="At">The time.</param>
public sealed record SnoozeEntry(SnoozeKind Kind, string Folder, string MessageId, DateTimeOffset At);

/// <summary>There are too many times kept (see <see cref="SnoozeNames.MaxEntries"/>): nothing more can be postponed until some come back.</summary>
public sealed class TooManySnoozesException() : Exception("Too many messages are postponed or awaited.");

/// <summary>Keeps the times of postponed messages and reminders of each mailbox (VNT-23): one small document per mailbox, apart from the user's settings.</summary>
public interface ISnoozeStore
{
    /// <summary>The times of <paramref name="mailbox"/>.</summary>
    Task<IReadOnlyList<SnoozeEntry>> GetAsync(string mailbox, CancellationToken cancellationToken);

    /// <summary>Changes the times atomically (read, <paramref name="change"/>, write); two changes at once never lose each other. Returns what is kept.</summary>
    /// <exception cref="TooManySnoozesException">The result has more than <see cref="SnoozeNames.MaxEntries"/> times; nothing is saved.</exception>
    Task<IReadOnlyList<SnoozeEntry>> UpdateAsync(string mailbox, Func<IReadOnlyList<SnoozeEntry>, IReadOnlyList<SnoozeEntry>> change, CancellationToken cancellationToken);
}

/// <summary>The times of one mailbox's postponed messages and reminders (VNT-22). Changes of one mailbox are applied one after another.</summary>
public interface ISnoozeSchedule
{
    /// <summary>Every time that is kept.</summary>
    Task<IReadOnlyList<SnoozeEntry>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Keeps these times; one that exists for the same kind, folder and message is replaced.</summary>
    /// <exception cref="TooManySnoozesException">There would be more than <see cref="SnoozeNames.MaxEntries"/>; nothing is kept.</exception>
    Task AddAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken);

    /// <summary>Forgets these times (found by kind, folder and message); one that is not there is ignored.</summary>
    Task RemoveAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken);
}

/// <summary>What waking the postponed mail did (VIN-221).</summary>
/// <param name="Woken">Messages that came back to the inbox, unread, because their time had come.</param>
/// <param name="Reminded">Sent messages that nobody answered in time: a flagged, unread copy was put into the inbox.</param>
public sealed record WakeResult(int Woken, int Reminded);

/// <summary>The names of the things that postponing mail keeps on the mail server itself, so that any Vinette instance (and any restart) sees them.</summary>
public static class SnoozeNames
{
    /// <summary>The folder postponed messages wait in; made when the first message is postponed.</summary>
    public const string Folder = "Snoozed";

    /// <summary>The fixed keyword every postponed message has (VNT-22): it says the message waits to come back; the time is in <see cref="ISnoozeSchedule"/>. "$" keeps it out of the labels.</summary>
    public const string WakeMark = "$VinetteWake";

    /// <summary>The keyword of before VNT-22 (with the time as Unix seconds after the dash): still understood, and used for a message that has no Message-ID to keep the time under.</summary>
    public const string WakePrefix = "$VinetteWake-";

    /// <summary>The keyword of before VNT-22 (with the time after the dash) on a sent message whose answer is awaited; <see cref="RemindMark"/> is on it too, to find it. Still understood.</summary>
    public const string RemindPrefix = "$VinetteRemind-";

    /// <summary>The fixed keyword every awaited sent message has; the time is in <see cref="ISnoozeSchedule"/> (or, for an older mark or a message without Message-ID, in <see cref="RemindPrefix"/>).</summary>
    public const string RemindMark = "$VinetteRemind";

    /// <summary>The most times (postponed messages and awaited answers together) a mailbox can have kept.</summary>
    public const int MaxEntries = 500;

    /// <summary>How far ahead a message can be postponed or an answer awaited.</summary>
    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(366);

    /// <summary>The longest Message-ID a time can be kept under.</summary>
    public const int MaxMessageIdLength = 400;

    /// <summary>
    /// Whether a time can be kept under this Message-ID in the user's settings (VNT-23): it is there, not too long and has no control characters. A message
    /// for which this is false gets the older keyword with the time in its name instead, so that it can still be postponed.
    /// </summary>
    public static bool CanKeepUnder([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? messageId) =>
        !string.IsNullOrEmpty(messageId) && messageId.Length <= MaxMessageIdLength && !messageId.Any(char.IsControl);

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
