namespace Vinette.Core.Sessions;

/// <summary>
/// Storage for sessions (in memory by default, Redis optionally). It only stores: idle and absolute timeouts
/// are enforced by the session service from <see cref="Session.LastSeenAt"/> and <see cref="Session.CreatedAt"/>.
/// </summary>
public interface ISessionStore
{
    Task AddAsync(Session session, CancellationToken cancellationToken);

    Task<Session?> GetAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Updates <see cref="Session.LastSeenAt"/>. Returns false when the session does not exist.</summary>
    Task<bool> TouchAsync(string sessionId, DateTimeOffset seenAt, CancellationToken cancellationToken);

    /// <summary>Replaces what the session keeps (new tokens after a refresh). Returns false when the session does not exist.</summary>
    Task<bool> ReplaceSecretAsync(string sessionId, ReadOnlyMemory<byte> protectedSecret, CancellationToken cancellationToken);

    /// <summary>Adds an extra account to a session unless it already has <paramref name="maxAccounts"/> (VIN-247). One step: two connects that arrive together cannot pass the limit.</summary>
    Task<AddAccountResult> AddAccountAsync(string sessionId, SessionAccount account, int maxAccounts, CancellationToken cancellationToken);

    /// <summary>Removes an extra account from a session. Returns false when the session or the account is not there.</summary>
    Task<bool> RemoveAccountAsync(string sessionId, string handle, CancellationToken cancellationToken);

    /// <summary>Returns false when the session did not exist.</summary>
    Task<bool> RemoveAsync(string sessionId, CancellationToken cancellationToken);

    /// <summary>Removes every session the predicate selects (expired ones). Returns how many were removed.</summary>
    Task<int> RemoveWhereAsync(Func<Session, bool> predicate, CancellationToken cancellationToken);

    /// <summary>The live entries of one mailbox (every browser it is signed in on), without scanning the whole store.</summary>
    Task<IReadOnlyList<Session>> ListForAddressAsync(string address, CancellationToken cancellationToken);

    /// <summary>Signs a mailbox out everywhere (password changed, access revoked). Returns the number of removed sessions.</summary>
    Task<int> RemoveAllForAddressAsync(string address, CancellationToken cancellationToken);
}
