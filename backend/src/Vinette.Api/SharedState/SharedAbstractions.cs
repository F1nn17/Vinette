using System.Globalization;

namespace Vinette.Api.SharedState;

/// <summary>Sign-in failure counters and locks (ADR-0011): in memory for one instance, in Redis for several.</summary>
public interface ILoginAttempts
{
    /// <summary>
    /// How long the caller must wait, or null when signing in is allowed. A <paramref name="knownDevice"/> (a browser that has signed in to this mailbox before,
    /// <c>TrustedDevices</c>) is let past the lock of the mailbox as a whole; the locks of the address and of the pair of address and mailbox still apply.
    /// </summary>
    ValueTask<TimeSpan?> GetRetryAfterAsync(string address, string? clientIp, CancellationToken cancellationToken, bool knownDevice = false);

    /// <summary>Records a wrong password.</summary>
    ValueTask RegisterFailureAsync(string address, string? clientIp, CancellationToken cancellationToken);

    /// <summary>A correct password: the mailbox and the pair start clean.</summary>
    ValueTask RegisterSuccessAsync(string address, string? clientIp, CancellationToken cancellationToken);
}

/// <summary>What one mailbox may send (ADR-0011): in memory for one instance, in Redis for several.</summary>
public interface ISendLimiter
{
    /// <summary>Asks to send one message to <paramref name="recipients"/> people. Null: allowed, and written down. Otherwise how long to wait.</summary>
    ValueTask<TimeSpan?> TryAcquireAsync(string mailbox, int recipients, CancellationToken cancellationToken);

    /// <summary>The same question without writing anything down.</summary>
    ValueTask<TimeSpan?> CheckAsync(string mailbox, int recipients, CancellationToken cancellationToken);
}

/// <summary>
/// Where a notification (a webhook, VIN-234) has got to in a mailbox: the numbering of the folder (<see cref="Validity"/>), the newest message already announced
/// (<see cref="Uid"/>), and which webhook the position belongs to (<see cref="Stamp"/>, when it was set), so a webhook that was changed starts afresh.
/// </summary>
public readonly record struct NotificationCursor(long Stamp, uint Validity, uint Uid);

/// <summary>
/// One announcement of a new message that waits to be delivered (VIN-286). Only the number of the message and when it arrived: whatever the receiver is told about the sender
/// or the subject is read from the mailbox when the call is made, so no mail data is kept in the queue.
/// </summary>
/// <param name="Uid">The number of the message in the folder.</param>
/// <param name="Attempt">How many times the call has been tried already (0 before the first).</param>
/// <param name="ArrivedMs">When the message arrived, Unix milliseconds.</param>
/// <param name="EnqueuedMs">When the announcement was queued, Unix milliseconds (the queue forgets announcements that are too old).</param>
public readonly record struct QueuedNotification(uint Uid, int Attempt, long ArrivedMs, long EnqueuedMs)
{
    /// <summary>The text form kept in Redis; the number is padded so that announcements due at the same moment sort by arrival.</summary>
    public string ToMember() => string.Create(CultureInfo.InvariantCulture, $"{Uid:D10}:{Attempt}:{ArrivedMs}:{EnqueuedMs}");

    public static bool TryParse(string? text, out QueuedNotification value)
    {
        value = default;
        var parts = text?.Split(':');
        if (parts is not { Length: 4 }
            || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var attempt)
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var arrived)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var enqueued))
        {
            return false;
        }

        value = new QueuedNotification(uid, attempt, arrived, enqueued);
        return true;
    }
}

/// <summary>What <see cref="INotificationCursors.ClaimAsync"/> hands out: the announcements to deliver now (oldest first), and how many were dropped for being too old.</summary>
public sealed record NotificationClaim(IReadOnlyList<QueuedNotification> Events, int Expired);

/// <summary>
/// The positions and the queues of the notifications (VIN-255, VIN-286, ADR-0011): in memory for one instance, in Redis for several, where they also outlive a restart.
/// The position says up to which message the mailbox has been looked at; the queue holds the announcements of the messages after the position's previous place that were not
/// delivered yet. A message is queued and the position moved past it in one step, so a message is queued exactly once whichever instance sees it first, and is never
/// forgotten between "claimed" and "announced": the queue keeps it until the call is answered, or given up. Everything belongs to one webhook (its <c>Stamp</c>): a call of an
/// older webhook finds the state gone or of another generation and changes nothing.
/// </summary>
public interface INotificationCursors
{
    /// <summary>The position kept under <paramref name="key"/>, or null.</summary>
    ValueTask<NotificationCursor?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Sets the starting point (what is in the folder now is not news), unless a position of the same webhook and the same numbering is already kept. A starting point that replaces another also empties the queue.</summary>
    ValueTask StartAsync(string key, NotificationCursor at, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the position from <paramref name="expected"/> to <paramref name="toUid"/> only if it is still <paramref name="expected"/>: of two instances that see the same message, one gets
    /// true and announces it, the other gets false.
    /// </summary>
    ValueTask<bool> AdvanceAsync(string key, NotificationCursor expected, uint toUid, CancellationToken cancellationToken);

    /// <summary>
    /// Queues <paramref name="events"/> (oldest first, all after <paramref name="expected"/>) and moves the position to the last one queued, in one step, only if the position is still
    /// <paramref name="expected"/>. At most <paramref name="capacity"/> announcements wait in the queue: of a burst the first ones that fit are queued and the position stops after them, so the rest
    /// is picked up from the mailbox in a later round, none is lost. Returns how many were queued (0 when the queue is full), or -1 when the position is no longer <paramref name="expected"/>
    /// (another instance moved it, the webhook was changed or removed).
    /// </summary>
    ValueTask<int> EnqueueAsync(string key, NotificationCursor expected, IReadOnlyList<QueuedNotification> events, int capacity, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Takes up to <paramref name="max"/> announcements that are due: they stay in the queue, but are not due again for <paramref name="lease"/>, so an instance that dies with them leaves them to
    /// the others after that time. Announcements older than <paramref name="maxAge"/> are dropped. Null if the webhook of <paramref name="stamp"/> is not the current one.
    /// </summary>
    ValueTask<NotificationClaim?> ClaimAsync(string key, long stamp, DateTimeOffset now, TimeSpan lease, TimeSpan maxAge, int max, CancellationToken cancellationToken);

    /// <summary>The call was answered: takes the announcement out of the queue and starts the count of failures over. False if it is not there (another instance did it, or the webhook was changed).</summary>
    ValueTask<bool> CompleteAsync(string key, long stamp, QueuedNotification notification, CancellationToken cancellationToken);

    /// <summary>The call failed: the announcement is due again at <paramref name="dueAt"/>, with the attempt counted. False if it is not in the queue any more.</summary>
    ValueTask<bool> RetryAsync(string key, long stamp, QueuedNotification notification, DateTimeOffset dueAt, CancellationToken cancellationToken);

    /// <summary>The allowed attempts are spent: takes the announcement out of the queue and counts one more failure in a row. Returns that count (0 if the announcement was not in the queue).</summary>
    ValueTask<int> GiveUpAsync(string key, long stamp, QueuedNotification notification, CancellationToken cancellationToken);

    /// <summary>Forgets the position and the queue (the webhook was removed or changed, the token revoked).</summary>
    ValueTask ForgetAsync(string key, CancellationToken cancellationToken);
}

/// <summary>The answer of <see cref="IAppTokenLimiter"/>: whether the count is still within the limit, and how long until the minute of the counter is over.</summary>
public readonly record struct TokenLimitDecision(bool Allowed, int RetryAfterSeconds);

/// <summary>
/// The limits of app tokens (VIN-275, ADR-0030): requests of one token, wrong tokens of one client address, tries of a mailbox password. Each counter is a fixed window of a minute.
/// In memory for one instance, in Redis (one atomic script per count) when instances must share the limit. A counter that cannot be read is never "allowed":
/// the Redis implementation throws <see cref="SharedStateUnavailableException"/> (the caller answers 503), the memory one refuses new names when it is full.
/// </summary>
public interface IAppTokenLimiter
{
    /// <summary>Counts one hit of <paramref name="key"/> in <paramref name="scope"/>; not allowed once the count passes <paramref name="max"/>.</summary>
    ValueTask<TokenLimitDecision> HitAsync(string scope, string key, int max, CancellationToken cancellationToken);

    /// <summary>The same question without counting: whether the key has already used up <paramref name="max"/> in this minute.</summary>
    ValueTask<TokenLimitDecision> PeekAsync(string scope, string key, int max, CancellationToken cancellationToken);
}
