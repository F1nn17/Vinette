using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="ISharedCounter"/> in Redis (VIN-275, VIN-294, ADR-0011): one counter per name, made by one Lua script (count, set the window on the first hit, read what is left of it), so two instances
/// cannot both count the same hit as the last one that fits. Every counter lives at most one window (its key is a digest, so no name is stored): the number of keys is bounded by the names seen in a
/// window. The wait comes from the clock of Redis. Redis away: <see cref="SharedStateUnavailableException"/> (503), never "zero hits".
/// </summary>
public sealed class RedisSharedCounter(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions) : ISharedCounter
{
    // KEYS[1]: the counter; ARGV[1]: the window in ms; ARGV[2]: '1' to count. Returns {count, ms left}.
    private const string Script = """
        local count
        if ARGV[2] == '1' then
          count = redis.call('INCR', KEYS[1])
        else
          count = tonumber(redis.call('GET', KEYS[1]) or '0')
        end
        local left = redis.call('PTTL', KEYS[1])
        if left < 0 and count > 0 then
          redis.call('PEXPIRE', KEYS[1], ARGV[1])
          left = tonumber(ARGV[1])
        end
        if left < 0 then left = 0 end
        return {count, left}
        """;

    public ValueTask<CounterReading> HitAsync(string scope, string key, TimeSpan window, CancellationToken cancellationToken) => EvaluateAsync(scope, key, window, count: true);

    public ValueTask<CounterReading> PeekAsync(string scope, string key, TimeSpan window, CancellationToken cancellationToken) => EvaluateAsync(scope, key, window, count: false);

    private async ValueTask<CounterReading> EvaluateAsync(string scope, string key, TimeSpan window, bool count)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentNullException.ThrowIfNull(key);
        var milliseconds = Math.Max(1000L, (long)window.TotalMilliseconds);
        var answer = await RedisGuard.RunAsync(() => redis.GetDatabase().ScriptEvaluateAsync(
            Script,
            [(RedisKey)(redisOptions.Value.KeyPrefix + "tokrl:" + scope + ":" + RedisSessionStore.Digest(key))],
            [milliseconds, count ? 1 : 0])).ConfigureAwait(false);

        var parts = (RedisResult[])answer!;
        var left = (long)parts[1];
        return new CounterReading((long)parts[0], (int)Math.Clamp((left + 999) / 1000, 1, Math.Max(1, milliseconds / 1000)));
    }
}
