namespace Vinette.Api.SharedState;

/// <summary>Sign-in failure counters and locks (ADR-0011): in memory for one instance, in Redis for several.</summary>
public interface ILoginAttempts
{
    /// <summary>
    /// How long the caller must wait, or null when signing in is allowed. A <paramref name="knownDevice"/> (a browser that has signed in to this mailbox before,
    /// <c>KnownDevice</c>) is let past the lock of the mailbox as a whole; the locks of the address and of the pair of address and mailbox still apply.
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

/// <summary>The positions of the notifications (VIN-255, ADR-0011): in memory for one instance, in Redis for several, where they also outlive a restart.</summary>
public interface INotificationCursors
{
    /// <summary>The position kept under <paramref name="key"/>, or null.</summary>
    ValueTask<NotificationCursor?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Sets the starting point (what is in the folder now is not news), unless a position of the same webhook and the same numbering is already kept.</summary>
    ValueTask StartAsync(string key, NotificationCursor at, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the position from <paramref name="expected"/> to <paramref name="toUid"/> only if it is still <paramref name="expected"/>: of two instances that see the same message, one gets
    /// true and announces it, the other gets false.
    /// </summary>
    ValueTask<bool> AdvanceAsync(string key, NotificationCursor expected, uint toUid, CancellationToken cancellationToken);

    /// <summary>Forgets the position (the webhook was removed or changed, the token revoked).</summary>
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
