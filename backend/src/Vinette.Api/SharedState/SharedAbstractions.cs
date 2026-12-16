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
