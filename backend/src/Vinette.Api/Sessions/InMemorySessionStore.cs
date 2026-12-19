using System.Collections.Concurrent;
using Vinette.Core.Sessions;

namespace Vinette.Api.Sessions;

/// <summary>Default session store: process memory. Sessions do not survive a restart and are not shared between instances.</summary>
public sealed class InMemorySessionStore : ISessionStore
{
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);

    public Task AddAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!sessions.TryAdd(session.Id, session))
        {
            throw new InvalidOperationException("A session with this id already exists.");
        }

        return Task.CompletedTask;
    }

    public Task<Session?> GetAsync(string sessionId, CancellationToken cancellationToken) =>
        Task.FromResult(sessions.GetValueOrDefault(sessionId));

    public Task<IReadOnlyList<Session>> ListForAddressAsync(string address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        return Task.FromResult<IReadOnlyList<Session>>([.. sessions.Values.Where(s => Vinette.Core.Mail.MailboxKey.Same(s.Address, address))]);
    }

    public Task<bool> TouchAsync(string sessionId, DateTimeOffset seenAt, CancellationToken cancellationToken)
    {
        while (sessions.TryGetValue(sessionId, out var current))
        {
            if (seenAt <= current.LastSeenAt || sessions.TryUpdate(sessionId, current with { LastSeenAt = seenAt }, current))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<bool> ReplaceSecretAsync(string sessionId, ReadOnlyMemory<byte> protectedSecret, CancellationToken cancellationToken)
    {
        while (sessions.TryGetValue(sessionId, out var current))
        {
            if (sessions.TryUpdate(sessionId, current with { ProtectedPassword = protectedSecret }, current))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<AddAccountResult> AddAccountAsync(string sessionId, SessionAccount account, int maxAccounts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        while (sessions.TryGetValue(sessionId, out var current))
        {
            var accounts = current.Accounts ?? [];
            if (accounts.Count >= maxAccounts)
            {
                return Task.FromResult(AddAccountResult.TooMany);
            }

            if (sessions.TryUpdate(sessionId, current with { Accounts = [.. accounts, account] }, current))
            {
                return Task.FromResult(AddAccountResult.Added);
            }
        }

        return Task.FromResult(AddAccountResult.NoSession);
    }

    public Task<bool> RemoveAccountAsync(string sessionId, string handle, CancellationToken cancellationToken)
    {
        while (sessions.TryGetValue(sessionId, out var current))
        {
            var accounts = current.Accounts ?? [];
            if (!accounts.Any(a => a.Handle == handle))
            {
                return Task.FromResult(false);
            }

            if (sessions.TryUpdate(sessionId, current with { Accounts = [.. accounts.Where(a => a.Handle != handle)] }, current))
            {
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    public Task<bool> RemoveAsync(string sessionId, CancellationToken cancellationToken) =>
        Task.FromResult(sessions.TryRemove(sessionId, out _));

    public Task<int> RemoveWhereAsync(Func<Session, bool> predicate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var removed = 0;
        foreach (var session in sessions.Values.Where(predicate))
        {
            if (sessions.TryRemove(session.Id, out _))
            {
                removed++;
            }
        }

        return Task.FromResult(removed);
    }

    public Task<int> RemoveAllForAddressAsync(string address, CancellationToken cancellationToken) =>
        RemoveWhereAsync(s => Vinette.Core.Mail.MailboxKey.Same(s.Address, address), cancellationToken);
}
