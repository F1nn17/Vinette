using System.Globalization;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary><see cref="INotificationCursors"/> in this process's memory: right for one instance; the positions and the queues are lost with a restart.</summary>
public sealed class InMemoryNotificationCursors : INotificationCursors
{
    private sealed class State(NotificationCursor cursor)
    {
        public NotificationCursor Cursor { get; set; } = cursor;

        public Dictionary<uint, (QueuedNotification Event, long DueMs)> Queue { get; } = [];

        public int Failures { get; set; }
    }

    private readonly Dictionary<string, State> states = new(StringComparer.Ordinal);

    public ValueTask<NotificationCursor?> GetAsync(string key, CancellationToken cancellationToken)
    {
        lock (states)
        {
            return ValueTask.FromResult<NotificationCursor?>(states.TryGetValue(key, out var state) ? state.Cursor : null);
        }
    }

    public ValueTask StartAsync(string key, NotificationCursor at, CancellationToken cancellationToken)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out var current) || current.Cursor.Stamp != at.Stamp || current.Cursor.Validity != at.Validity)
            {
                states[key] = new State(at);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> AdvanceAsync(string key, NotificationCursor expected, uint toUid, CancellationToken cancellationToken)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out var state) || state.Cursor != expected)
            {
                return ValueTask.FromResult(false);
            }

            state.Cursor = expected with { Uid = toUid };
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<int> EnqueueAsync(string key, NotificationCursor expected, IReadOnlyList<QueuedNotification> events, int capacity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        lock (states)
        {
            if (!states.TryGetValue(key, out var state) || state.Cursor != expected)
            {
                return ValueTask.FromResult(-1);
            }

            var accepted = 0;
            foreach (var item in events)
            {
                if (state.Queue.Count >= capacity)
                {
                    break;
                }

                state.Queue[item.Uid] = (item, now.ToUnixTimeMilliseconds());
                state.Cursor = state.Cursor with { Uid = item.Uid };
                accepted++;
            }

            return ValueTask.FromResult(accepted);
        }
    }

    public ValueTask<NotificationClaim?> ClaimAsync(string key, long stamp, DateTimeOffset now, TimeSpan lease, TimeSpan maxAge, int max, CancellationToken cancellationToken)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out var state) || state.Cursor.Stamp != stamp)
            {
                return ValueTask.FromResult<NotificationClaim?>(null);
            }

            var nowMs = now.ToUnixTimeMilliseconds();
            var claimed = new List<QueuedNotification>();
            var expired = 0;
            foreach (var (uid, entry) in state.Queue.Where(e => e.Value.DueMs <= nowMs).OrderBy(e => e.Value.DueMs).ThenBy(e => e.Key).Take(max).ToList())
            {
                if (maxAge > TimeSpan.Zero && nowMs - entry.Event.EnqueuedMs > maxAge.TotalMilliseconds)
                {
                    _ = state.Queue.Remove(uid);
                    expired++;
                    continue;
                }

                state.Queue[uid] = (entry.Event, nowMs + (long)lease.TotalMilliseconds);
                claimed.Add(entry.Event);
            }

            return ValueTask.FromResult<NotificationClaim?>(new NotificationClaim([.. claimed.OrderBy(e => e.Uid)], expired));
        }
    }

    public ValueTask<bool> CompleteAsync(string key, long stamp, QueuedNotification notification, CancellationToken cancellationToken)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out var state) || state.Cursor.Stamp != stamp)
            {
                return ValueTask.FromResult(false);
            }

            state.Failures = 0;
            return ValueTask.FromResult(state.Queue.Remove(notification.Uid));
        }
    }

    public ValueTask<bool> RetryAsync(string key, long stamp, QueuedNotification notification, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out var state) || state.Cursor.Stamp != stamp || !state.Queue.ContainsKey(notification.Uid))
            {
                return ValueTask.FromResult(false);
            }

            state.Queue[notification.Uid] = (notification with { Attempt = notification.Attempt + 1 }, dueAt.ToUnixTimeMilliseconds());
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<int> GiveUpAsync(string key, long stamp, QueuedNotification notification, CancellationToken cancellationToken)
    {
        lock (states)
        {
            if (!states.TryGetValue(key, out var state) || state.Cursor.Stamp != stamp || !state.Queue.Remove(notification.Uid))
            {
                return ValueTask.FromResult(0);
            }

            return ValueTask.FromResult(++state.Failures);
        }
    }

    public ValueTask ForgetAsync(string key, CancellationToken cancellationToken)
    {
        lock (states)
        {
            _ = states.Remove(key);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="INotificationCursors"/> in Redis (ADR-0011, VIN-255, VIN-286): the position is one string per notification ("stamp:validity:uid") under a hash of the key, never the address; the queue is a
/// sorted set next to it (a member per announcement, "uid:attempt:arrived:queued", scored by when it is due), and a counter of failures in a row. "Queue these and move on only if the position is still
/// where I saw it" is one Lua script, so two instances cannot both queue a message and the position never passes a message that is not in the queue; every other change checks that the position
/// still belongs to the same webhook, so a late call of a changed or removed webhook finds nothing to change. The position outlives a restart, and so does the queue: mail that arrived while the server
/// was down is announced afterwards. The keys expire after <see cref="Lifetime"/> without a change (longer than a token lives). Redis away: <see cref="SharedStateUnavailableException"/>; the round is
/// tried again later, nothing is announced twice or lost because of it.
/// </summary>
public sealed class RedisNotificationCursors(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions) : INotificationCursors
{
    /// <summary>Tokens live at most a year; the position is kept a little longer than that without a change.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(400);

    // KEYS: the position, the queue, the failures; ARGV: wanted value, "stamp:validity:" prefix to compare, ttl ms. Sets (and empties the queue) unless a position of the same webhook and numbering is there.
    private const string StartScript = """
        local current = redis.call('GET', KEYS[1])
        if current and string.sub(current, 1, string.len(ARGV[2])) == ARGV[2] then return 0 end
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[3])
        redis.call('DEL', KEYS[2], KEYS[3])
        return 1
        """;

    // KEYS[1]: the position; ARGV: expected value, new value, ttl ms.
    private const string AdvanceScript = """
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
        return 1
        """;

    // KEYS: the position, the queue; ARGV: expected value, ttl ms, capacity, "stamp:validity:" of the new position, now ms, then the members (oldest first).
    // Returns -1 if the position is not the expected one, else how many were queued (the position moves to the last of them).
    private const string EnqueueScript = """
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return -1 end
        local room = tonumber(ARGV[3]) - redis.call('ZCARD', KEYS[2])
        local accepted = 0
        local last = nil
        for i = 6, #ARGV do
          if accepted >= room then break end
          redis.call('ZADD', KEYS[2], tonumber(ARGV[5]), ARGV[i])
          last = string.match(ARGV[i], '^0*(%d+):')
          accepted = accepted + 1
        end
        if accepted > 0 then
          redis.call('SET', KEYS[1], ARGV[4] .. last, 'PX', ARGV[2])
          redis.call('PEXPIRE', KEYS[2], ARGV[2])
        end
        return accepted
        """;

    // KEYS: the position, the queue; ARGV: "stamp:" of the webhook, now ms, lease ms, max age ms (0: none), max count.
    // Returns {-1} if the position belongs to another webhook, else {expired count, member, member, ...}; what it returns is due again after the lease.
    private const string ClaimScript = """
        local cursor = redis.call('GET', KEYS[1])
        if not cursor or string.sub(cursor, 1, string.len(ARGV[1])) ~= ARGV[1] then return {-1} end
        local now = tonumber(ARGV[2])
        local maxAge = tonumber(ARGV[4])
        local due = redis.call('ZRANGEBYSCORE', KEYS[2], '-inf', now, 'LIMIT', 0, tonumber(ARGV[5]))
        local result = {0}
        for _, member in ipairs(due) do
          local queued = tonumber(string.match(member, '^%d+:%d+:%-?%d+:(%d+)$'))
          if maxAge > 0 and queued and now - queued > maxAge then
            redis.call('ZREM', KEYS[2], member)
            result[1] = result[1] + 1
          else
            redis.call('ZADD', KEYS[2], now + tonumber(ARGV[3]), member)
            result[#result + 1] = member
          end
        end
        return result
        """;

    // KEYS: the position, the queue, the failures; ARGV: "stamp:" of the webhook, member.
    private const string CompleteScript = """
        local cursor = redis.call('GET', KEYS[1])
        if not cursor or string.sub(cursor, 1, string.len(ARGV[1])) ~= ARGV[1] then return 0 end
        redis.call('DEL', KEYS[3])
        return redis.call('ZREM', KEYS[2], ARGV[2])
        """;

    // KEYS: the position, the queue; ARGV: "stamp:" of the webhook, the member now, the member to put in its place, due ms.
    private const string RetryScript = """
        local cursor = redis.call('GET', KEYS[1])
        if not cursor or string.sub(cursor, 1, string.len(ARGV[1])) ~= ARGV[1] then return 0 end
        if redis.call('ZREM', KEYS[2], ARGV[2]) == 0 then return 0 end
        redis.call('ZADD', KEYS[2], tonumber(ARGV[4]), ARGV[3])
        return 1
        """;

    // KEYS: the position, the queue, the failures; ARGV: "stamp:" of the webhook, member, ttl ms. Returns the failures in a row, 0 if the member was not in the queue.
    private const string GiveUpScript = """
        local cursor = redis.call('GET', KEYS[1])
        if not cursor or string.sub(cursor, 1, string.len(ARGV[1])) ~= ARGV[1] then return 0 end
        if redis.call('ZREM', KEYS[2], ARGV[2]) == 0 then return 0 end
        local count = redis.call('INCR', KEYS[3])
        redis.call('PEXPIRE', KEYS[3], ARGV[3])
        return count
        """;

    public async ValueTask<NotificationCursor?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var text = await RunAsync(() => redis.GetDatabase().StringGetAsync(KeyOf(key))).ConfigureAwait(false);
        return Parse(text);
    }

    public async ValueTask StartAsync(string key, NotificationCursor at, CancellationToken cancellationToken) =>
        _ = await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(StartScript, Keys(key), [Format(at), string.Create(CultureInfo.InvariantCulture, $"{at.Stamp}:{at.Validity}:"), TtlMs])).ConfigureAwait(false);

    public async ValueTask<bool> AdvanceAsync(string key, NotificationCursor expected, uint toUid, CancellationToken cancellationToken)
    {
        var moved = await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(AdvanceScript, [KeyOf(key)], [Format(expected), Format(expected with { Uid = toUid }), TtlMs])).ConfigureAwait(false);
        return (long)moved == 1;
    }

    public async ValueTask<int> EnqueueAsync(string key, NotificationCursor expected, IReadOnlyList<QueuedNotification> events, int capacity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        var arguments = new List<RedisValue>(events.Count + 5)
        {
            Format(expected),
            TtlMs,
            capacity,
            string.Create(CultureInfo.InvariantCulture, $"{expected.Stamp}:{expected.Validity}:"),
            now.ToUnixTimeMilliseconds(),
        };
        arguments.AddRange(events.Select(e => (RedisValue)e.ToMember()));
        var result = await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(EnqueueScript, Keys(key)[..2], [.. arguments])).ConfigureAwait(false);
        return (int)(long)result;
    }

    public async ValueTask<NotificationClaim?> ClaimAsync(string key, long stamp, DateTimeOffset now, TimeSpan lease, TimeSpan maxAge, int max, CancellationToken cancellationToken)
    {
        var result = await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(ClaimScript, Keys(key)[..2], [StampPrefix(stamp), now.ToUnixTimeMilliseconds(), (long)lease.TotalMilliseconds, (long)maxAge.TotalMilliseconds, max])).ConfigureAwait(false);
        var items = (RedisResult[])result!;
        var expired = (long)items[0];
        if (expired < 0)
        {
            return null;
        }

        var events = new List<QueuedNotification>();
        foreach (var item in items.Skip(1))
        {
            if (QueuedNotification.TryParse((string?)item, out var parsed))
            {
                events.Add(parsed);
            }
        }

        return new NotificationClaim([.. events.OrderBy(e => e.Uid)], (int)expired);
    }

    public async ValueTask<bool> CompleteAsync(string key, long stamp, QueuedNotification notification, CancellationToken cancellationToken) =>
        (long)await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(CompleteScript, Keys(key), [StampPrefix(stamp), notification.ToMember()])).ConfigureAwait(false) == 1;

    public async ValueTask<bool> RetryAsync(string key, long stamp, QueuedNotification notification, DateTimeOffset dueAt, CancellationToken cancellationToken) =>
        (long)await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(RetryScript, Keys(key)[..2], [StampPrefix(stamp), notification.ToMember(), (notification with { Attempt = notification.Attempt + 1 }).ToMember(), dueAt.ToUnixTimeMilliseconds()])).ConfigureAwait(false) == 1;

    public async ValueTask<int> GiveUpAsync(string key, long stamp, QueuedNotification notification, CancellationToken cancellationToken) =>
        (int)(long)await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(GiveUpScript, Keys(key), [StampPrefix(stamp), notification.ToMember(), TtlMs])).ConfigureAwait(false);

    public async ValueTask ForgetAsync(string key, CancellationToken cancellationToken) =>
        _ = await RunAsync(() => redis.GetDatabase().KeyDeleteAsync(Keys(key))).ConfigureAwait(false);

    private static long TtlMs => (long)Lifetime.TotalMilliseconds;

    private static string StampPrefix(long stamp) => string.Create(CultureInfo.InvariantCulture, $"{stamp}:");

    private static string Format(NotificationCursor cursor) =>
        string.Create(CultureInfo.InvariantCulture, $"{cursor.Stamp}:{cursor.Validity}:{cursor.Uid}");

    private static NotificationCursor? Parse(RedisValue text)
    {
        if (text.IsNullOrEmpty)
        {
            return null;
        }

        var parts = ((string)text!).Split(':');
        return parts.Length == 3
            && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var stamp)
            && uint.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var validity)
            && uint.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid)
            ? new NotificationCursor(stamp, validity, uid)
            : null;
    }

    private RedisKey KeyOf(string key) => redisOptions.Value.KeyPrefix + "notify:" + RedisSessionStore.Digest(key);

    /// <summary>The position, the queue and the failures of one notification, in the order the scripts take them.</summary>
    private RedisKey[] Keys(string key)
    {
        var position = KeyOf(key);
        return [position, position.Append(":q"), position.Append(":f")];
    }

    private static async Task<T> RunAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }
}
