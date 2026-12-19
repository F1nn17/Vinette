using System.Globalization;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary><see cref="INotificationCursors"/> in this process's memory: right for one instance; the positions are lost with a restart.</summary>
public sealed class InMemoryNotificationCursors : INotificationCursors
{
    private readonly Dictionary<string, NotificationCursor> cursors = new(StringComparer.Ordinal);

    public ValueTask<NotificationCursor?> GetAsync(string key, CancellationToken cancellationToken)
    {
        lock (cursors)
        {
            return ValueTask.FromResult<NotificationCursor?>(cursors.TryGetValue(key, out var cursor) ? cursor : null);
        }
    }

    public ValueTask StartAsync(string key, NotificationCursor at, CancellationToken cancellationToken)
    {
        lock (cursors)
        {
            if (!cursors.TryGetValue(key, out var current) || current.Stamp != at.Stamp || current.Validity != at.Validity)
            {
                cursors[key] = at;
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> AdvanceAsync(string key, NotificationCursor expected, uint toUid, CancellationToken cancellationToken)
    {
        lock (cursors)
        {
            if (!cursors.TryGetValue(key, out var current) || current != expected)
            {
                return ValueTask.FromResult(false);
            }

            cursors[key] = expected with { Uid = toUid };
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask ForgetAsync(string key, CancellationToken cancellationToken)
    {
        lock (cursors)
        {
            _ = cursors.Remove(key);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="INotificationCursors"/> in Redis (ADR-0011, VIN-255): one string per notification ("stamp:validity:uid") under a hash of the key, never the address. "Move on only if it is
/// still where I saw it" is one Lua script, so two instances cannot both announce a message; the position outlives a restart, so mail that arrived while the server was down is
/// announced afterwards. The key expires after <see cref="Lifetime"/> without a change (longer than a token lives). Redis away: <see cref="SharedStateUnavailableException"/>; the round is
/// tried again later, nothing is announced twice or lost because of it.
/// </summary>
public sealed class RedisNotificationCursors(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions) : INotificationCursors
{
    /// <summary>Tokens live at most a year; the position is kept a little longer than that without a change.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(400);

    // KEYS[1]: the position; ARGV: wanted value, "stamp:validity:" prefix to compare, ttl ms. Sets unless a position of the same webhook and numbering is there.
    private const string StartScript = """
        local current = redis.call('GET', KEYS[1])
        if current and string.sub(current, 1, string.len(ARGV[2])) == ARGV[2] then return 0 end
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[3])
        return 1
        """;

    // KEYS[1]: the position; ARGV: expected value, new value, ttl ms.
    private const string AdvanceScript = """
        if redis.call('GET', KEYS[1]) ~= ARGV[1] then return 0 end
        redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
        return 1
        """;

    public async ValueTask<NotificationCursor?> GetAsync(string key, CancellationToken cancellationToken)
    {
        var text = await RunAsync(() => redis.GetDatabase().StringGetAsync(KeyOf(key))).ConfigureAwait(false);
        return Parse(text);
    }

    public async ValueTask StartAsync(string key, NotificationCursor at, CancellationToken cancellationToken) =>
        _ = await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(StartScript, [KeyOf(key)], [Format(at), string.Create(CultureInfo.InvariantCulture, $"{at.Stamp}:{at.Validity}:"), (long)Lifetime.TotalMilliseconds])).ConfigureAwait(false);

    public async ValueTask<bool> AdvanceAsync(string key, NotificationCursor expected, uint toUid, CancellationToken cancellationToken)
    {
        var moved = await RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(AdvanceScript, [KeyOf(key)], [Format(expected), Format(expected with { Uid = toUid }), (long)Lifetime.TotalMilliseconds])).ConfigureAwait(false);
        return (long)moved == 1;
    }

    public async ValueTask ForgetAsync(string key, CancellationToken cancellationToken) =>
        _ = await RunAsync(() => redis.GetDatabase().KeyDeleteAsync(KeyOf(key))).ConfigureAwait(false);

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
