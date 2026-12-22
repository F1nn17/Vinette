using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Core.Sessions;

namespace Vinette.Api.Sessions;

/// <summary>
/// Session store in Redis, for several Vinette instances. A session is a hash under <c>{prefix}session:{SHA-256 of the id}</c>; the key
/// expires on its own after the longest possible session life, so a Redis restart or a forgotten session cannot pile up.
/// <c>{prefix}address:{SHA-256 of the mailbox}</c> is a set of the keys of the sessions of one mailbox, for "sign out everywhere".
/// The id of a session is the cookie value: whoever holds it is signed in. So it is not written to Redis as it is (VIN-160): the key holds only its
/// hash, and the id itself is kept encrypted (by <see cref="ICredentialProtector"/>, like the password) for the places that need it back; somebody who
/// can read Redis (a backup, a replica without a password, MONITOR) sees neither the cookie values nor the addresses. The password is stored exactly as
/// the instance gives it: already encrypted.
/// </summary>
public sealed class RedisSessionStore(
    IConnectionMultiplexer redis,
    IOptions<RedisOptions> redisOptions,
    IOptions<SessionLifetimeOptions> lifetimeOptions,
    ICredentialProtector protector,
    ISecurityJournal? journal = null) : ISessionStore, ISecurityReplay
{
    private const string Sid = "sid";
    private const string Address = "address";
    private const string Password = "password";
    private const string Created = "created";
    private const string Seen = "seen";
    private const string Remember = "remember";
    private const string ClientIp = "ip";
    private const string Kind = "kind";
    private const string Browser = "browser";
    private const string OperatingSystem = "os";
    private const string AccountPrefix = "acct:";

    // Creates a session unless its id exists; KEYS: session, address set; ARGV: lifetime in seconds, session id, then field and value pairs.
    private const string AddScript = """
        if redis.call('EXISTS', KEYS[1]) == 1 then return 0 end
        redis.call('HSET', KEYS[1], unpack(ARGV, 3))
        redis.call('EXPIRE', KEYS[1], ARGV[1])
        redis.call('SADD', KEYS[2], ARGV[2])
        redis.call('EXPIRE', KEYS[2], ARGV[1])
        return 1
        """;

    // Moves "seen" forward only: concurrent requests of one session cannot move it back.
    private const string TouchScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
        local current = tonumber(redis.call('HGET', KEYS[1], 'seen'))
        if current == nil or tonumber(ARGV[1]) > current then redis.call('HSET', KEYS[1], 'seen', ARGV[1]) end
        return 1
        """;

    // Replaces the secret of a session that exists (a refreshed token set); it never creates one.
    private const string ReplaceScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
        redis.call('HSET', KEYS[1], 'password', ARGV[1])
        return 1
        """;

    // Adds an extra account unless the session has ARGV[3] of them or does not exist; 1 added, 0 too many, -1 no session.
    private const string AddAccountScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return -1 end
        local count = 0
        for _, field in ipairs(redis.call('HKEYS', KEYS[1])) do
            if string.sub(field, 1, 5) == 'acct:' then count = count + 1 end
        end
        if count >= tonumber(ARGV[3]) then return 0 end
        redis.call('HSET', KEYS[1], ARGV[1], ARGV[2])
        return 1
        """;

    // Removes one extra account of a session that exists.
    private const string RemoveAccountScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 0 end
        return redis.call('HDEL', KEYS[1], ARGV[1])
        """;

    private readonly string prefix = redisOptions.Value.KeyPrefix;

    // The longest a session can live is the "stay signed in" period; the services enforce the exact limits.
    private readonly TimeSpan keyLifetime = lifetimeOptions.Value.RememberMeLifetime + TimeSpan.FromMinutes(5);

    private IDatabase Database => redis.GetDatabase();

    /// <summary>The name a session goes by in Redis: the SHA-256 of its id, in hexadecimal.</summary>
    internal static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private string SessionKey(string id) => SessionKeyOfDigest(Digest(id));

    private string SessionKeyOfDigest(string digest) => $"{prefix}session:{digest}";

    private string AddressKey(string address) => $"{prefix}address:{Digest(Vinette.Core.Mail.MailboxKey.Of(address))}";

    public async Task AddAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();

        // One script, so that "create unless it exists" is a single answer: 1 (created) or 0 (the id exists). A transaction with a
        // condition answered "false" for an aborted transaction too (for instance a slow check under load), which was then
        // reported as a duplicate; here a failure is an exception, and 0 can only mean that the key is there.
        var entries = ToEntries(session);
        entries = [.. entries, new HashEntry(Sid, protector.Protect(session.Id).ToArray())];
        var key = Digest(session.Id);
        var arguments = new List<RedisValue> { (long)keyLifetime.TotalSeconds, key };
        foreach (var entry in entries)
        {
            arguments.Add(entry.Name);
            arguments.Add(entry.Value);
        }

        var created = await Database
            .ScriptEvaluateAsync(AddScript, [(RedisKey)SessionKey(session.Id), (RedisKey)AddressKey(session.Address)], [.. arguments])
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if ((long)created != 1)
        {
            throw new InvalidOperationException("A session with this id already exists.");
        }
    }

    public async Task<Session?> GetAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = await Database.HashGetAllAsync(SessionKey(sessionId)).WaitAsync(cancellationToken).ConfigureAwait(false);
        return FromEntries(sessionId, entries);
    }

    public async Task<IReadOnlyList<Session>> ListForAddressAsync(string address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        cancellationToken.ThrowIfCancellationRequested();
        var digests = await Database.SetMembersAsync(AddressKey(address)).WaitAsync(cancellationToken).ConfigureAwait(false);
        var found = new List<Session>();
        foreach (var digest in digests)
        {
            var entries = await Database.HashGetAllAsync(SessionKeyOfDigest(digest.ToString())).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (IdOf(entries) is { } id && FromEntries(id, entries) is { } session)
            {
                found.Add(session);
            }
        }

        return found;
    }

    public async Task<bool> TouchAsync(string sessionId, DateTimeOffset seenAt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await Database
            .ScriptEvaluateAsync(TouchScript, [(RedisKey)SessionKey(sessionId)], [(RedisValue)seenAt.ToUnixTimeMilliseconds()])
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        return (long)result == 1;
    }

    public async Task<bool> ReplaceSecretAsync(string sessionId, ReadOnlyMemory<byte> protectedSecret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await Database
            .ScriptEvaluateAsync(ReplaceScript, [(RedisKey)SessionKey(sessionId)], [(RedisValue)protectedSecret.ToArray()])
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        return (long)result == 1;
    }

    public async Task<AddAccountResult> AddAccountAsync(string sessionId, SessionAccount account, int maxAccounts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        cancellationToken.ThrowIfCancellationRequested();
        var result = (long)await Database
            .ScriptEvaluateAsync(AddAccountScript, [(RedisKey)SessionKey(sessionId)], [(RedisValue)(AccountPrefix + account.Handle), (RedisValue)SerializeAccount(account), (RedisValue)maxAccounts])
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        return result switch { 1 => AddAccountResult.Added, 0 => AddAccountResult.TooMany, _ => AddAccountResult.NoSession };
    }

    public async Task<bool> RemoveAccountAsync(string sessionId, string handle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var primary = journal?.Primary;
        var result = await Database
            .ScriptEvaluateAsync(RemoveAccountScript, [(RedisKey)SessionKey(sessionId)], [(RedisValue)(AccountPrefix + handle)])
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if ((long)result != 1)
        {
            return false;
        }

        if (journal is not null)
        {
            await journal.WrittenAsync("session", primary, [new SecurityRecord(SecurityOps.SessionAccountRemove, Digest(sessionId), handle)]).ConfigureAwait(false);
        }

        return true;
    }

    // The password inside is already encrypted by the caller; the rest is the login and the ids, kept like the address of the session.
    private static string SerializeAccount(SessionAccount account) => System.Text.Json.JsonSerializer.Serialize(new StoredAccount(
        account.Handle, account.ServerId, account.Login, Convert.ToBase64String(account.ProtectedPassword.Span), account.ConnectedAt.ToUnixTimeMilliseconds()));

    private static SessionAccount? DeserializeAccount(string text)
    {
        try
        {
            var stored = System.Text.Json.JsonSerializer.Deserialize<StoredAccount>(text);
            return stored is null ? null : new SessionAccount(stored.Handle, stored.ServerId, stored.Login, Convert.FromBase64String(stored.Password), DateTimeOffset.FromUnixTimeMilliseconds(stored.Connected));
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or FormatException or ArgumentOutOfRangeException)
        {
            return null; // damaged: the account is absent
        }
    }

    private sealed record StoredAccount(string Handle, string ServerId, string Login, string Password, long Connected);

    public async Task<bool> RemoveAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var primary = journal?.Primary;
        var digest = Digest(sessionId);
        var removed = await RemoveByDigestAsync(digest, cancellationToken).ConfigureAwait(false);
        if (removed && journal is not null)
        {
            await journal.WrittenAsync("session", primary, [Ended(digest)]).ConfigureAwait(false);
        }

        return removed;
    }

    private static SecurityRecord Ended(string digest) => new(SecurityOps.SessionEnd, digest, string.Empty);

    private async Task<bool> RemoveByDigestAsync(string digest, CancellationToken cancellationToken)
    {
        var key = SessionKeyOfDigest(digest);
        var address = await Database.HashGetAsync(key, Address).WaitAsync(cancellationToken).ConfigureAwait(false);
        var removed = await Database.KeyDeleteAsync(key).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (address.HasValue)
        {
            await Database.SetRemoveAsync(AddressKey(address.ToString()), digest).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    public async Task<int> RemoveWhereAsync(Func<Session, bool> predicate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var removed = 0;
        var database = Database;
        var sessionPrefix = $"{prefix}session:";
        foreach (var server in redis.GetServers().Where(s => !s.IsReplica && s.IsConnected))
        {
            await foreach (var key in server.KeysAsync(database.Database, $"{sessionPrefix}*").WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                // The predicate looks at times, not at the id: it is given the name the session goes by in Redis, so that a sweep of the whole
                // store does not decrypt every id.
                var digest = key.ToString()[sessionPrefix.Length..];
                var session = FromEntries(digest, await database.HashGetAllAsync(key).WaitAsync(cancellationToken).ConfigureAwait(false));
                if (session is not null && predicate(session) && await RemoveByDigestAsync(digest, cancellationToken).ConfigureAwait(false))
                {
                    removed++;
                }
            }
        }

        return removed;
    }

    public async Task<int> RemoveAllForAddressAsync(string address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        cancellationToken.ThrowIfCancellationRequested();
        var addressKey = AddressKey(address);
        var digests = await Database.SetMembersAsync(addressKey).WaitAsync(cancellationToken).ConfigureAwait(false);
        var primary = journal?.Primary;
        var ended = new List<SecurityRecord>();
        foreach (var digest in digests)
        {
            if (await Database.KeyDeleteAsync(SessionKeyOfDigest(digest.ToString())).WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                ended.Add(Ended(digest.ToString()));
            }
        }

        await Database.KeyDeleteAsync(addressKey).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (journal is not null && ended.Count > 0)
        {
            await journal.WrittenAsync("session", primary, ended).ConfigureAwait(false);
        }

        return ended.Count;
    }

    bool ISecurityReplay.Covers(string op) => op is SecurityOps.SessionEnd or SecurityOps.SessionAccountRemove;

    async Task<ReplayOutcome> ISecurityReplay.ReplayAsync(SecurityRecord record, CancellationToken cancellationToken)
    {
        var done = record.Op == SecurityOps.SessionEnd
            ? await RemoveByDigestAsync(record.Subject, cancellationToken).ConfigureAwait(false)
            : (long)await Database
                .ScriptEvaluateAsync(RemoveAccountScript, [(RedisKey)SessionKeyOfDigest(record.Subject)], [(RedisValue)(AccountPrefix + record.Value)])
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false) == 1;
        return done ? ReplayOutcome.Applied : ReplayOutcome.Unchanged;
    }

    private static HashEntry[] ToEntries(Session session)
    {
        var entries = new List<HashEntry>
        {
            new(Address, session.Address),
            new(Password, session.ProtectedPassword.ToArray()),
            new(Created, session.CreatedAt.ToUnixTimeMilliseconds()),
            new(Seen, session.LastSeenAt.ToUnixTimeMilliseconds()),
            new(Remember, session.RememberMe ? 1 : 0),
        };
        if (session.ClientIp is not null)
        {
            entries.Add(new HashEntry(ClientIp, session.ClientIp));
        }

        if (session.Kind != SessionSecretKind.Password)
        {
            entries.Add(new HashEntry(Kind, (int)session.Kind)); // absent means a password: sessions written before the SSO mode stay valid
        }

        // Absent in sessions written before the list of sessions (VIN-331): they are shown as an unknown device.
        if (session.Device?.Browser is { } browser)
        {
            entries.Add(new HashEntry(Browser, browser));
        }

        if (session.Device?.System is { } system)
        {
            entries.Add(new HashEntry(OperatingSystem, system));
        }

        return [.. entries];
    }

    /// <summary>The id of a session, decrypted from what it is stored with; null if it is not there or the keys are gone.</summary>
    private string? IdOf(HashEntry[] entries)
    {
        var sid = entries.FirstOrDefault(e => e.Name == Sid).Value;
        if (!sid.HasValue)
        {
            return null;
        }

        try
        {
            return protector.Unprotect((byte[])sid!);
        }
        catch (CryptographicException)
        {
            return null; // the key ring changed: nobody can use this session
        }
    }

    private static Session? FromEntries(string id, HashEntry[] entries)
    {
        if (entries.Length == 0)
        {
            return null;
        }

        var fields = entries.ToDictionary(e => e.Name.ToString(), e => e.Value, StringComparer.Ordinal);
        if (!fields.TryGetValue(Address, out var address)
            || !fields.TryGetValue(Password, out var password)
            || !fields.TryGetValue(Created, out var created)
            || !fields.TryGetValue(Seen, out var seen))
        {
            return null; // a half-written or foreign record is treated as absent
        }

        try
        {
            return new Session(
                id,
                address.ToString(),
                (byte[])password!,
                DateTimeOffset.FromUnixTimeMilliseconds((long)created),
                DateTimeOffset.FromUnixTimeMilliseconds((long)seen),
                fields.TryGetValue(Remember, out var remember) && (long)remember == 1,
                fields.TryGetValue(ClientIp, out var ip) ? ip.ToString() : null,
                fields.TryGetValue(Kind, out var kind) && Enum.IsDefined((SessionSecretKind)(int)kind) ? (SessionSecretKind)(int)kind : SessionSecretKind.Password,
                [.. fields.Where(f => f.Key.StartsWith(AccountPrefix, StringComparison.Ordinal)).Select(f => DeserializeAccount(f.Value.ToString())).OfType<SessionAccount>()],
                new SessionDevice(
                    fields.TryGetValue(Browser, out var browser) ? browser.ToString() : null,
                    fields.TryGetValue(OperatingSystem, out var system) ? system.ToString() : null));
        }
        catch (Exception exception) when (exception is InvalidCastException or OverflowException or ArgumentOutOfRangeException or NullReferenceException)
        {
            return null; // a field that is not what this store wrote (damaged, or written by hand): the session is absent, not a server error (HAI-1154)
        }
    }
}
