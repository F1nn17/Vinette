using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="IAppTokenLimiter"/> in Redis (VIN-275, ADR-0011): one counter per name, made by one Lua script (count, set the minute on the first hit, read what is left of it),
/// so two instances cannot both count the same hit as the last one that fits. Every counter lives at most a minute (its key is a digest, so no name is stored): the number of keys
/// is bounded by the names seen in a minute. The wait comes from the clock of Redis. Redis away: <see cref="SharedStateUnavailableException"/> (503), never "allowed".
/// </summary>
public sealed class RedisAppTokenLimiter(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions) : IAppTokenLimiter
{
    private const int WindowMilliseconds = 60_000;

    // KEYS[1]: the counter; ARGV[1]: the minute in ms; ARGV[2]: '1' to count. Returns {count, ms left}.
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

    public ValueTask<TokenLimitDecision> HitAsync(string scope, string key, int max, CancellationToken cancellationToken) => EvaluateAsync(scope, key, max, count: true);

    public ValueTask<TokenLimitDecision> PeekAsync(string scope, string key, int max, CancellationToken cancellationToken) => EvaluateAsync(scope, key, max, count: false);

    private async ValueTask<TokenLimitDecision> EvaluateAsync(string scope, string key, int max, bool count)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentNullException.ThrowIfNull(key);
        RedisResult answer;
        try
        {
            answer = await redis.GetDatabase().ScriptEvaluateAsync(
                Script,
                [(RedisKey)(redisOptions.Value.KeyPrefix + "tokrl:" + scope + ":" + RedisSessionStore.Digest(key))],
                [WindowMilliseconds, count ? 1 : 0]).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }

        var parts = (RedisResult[])answer!;
        var used = (long)parts[0];
        var left = (long)parts[1];
        var retry = (int)Math.Clamp((left + 999) / 1000, 1, 60);
        return new TokenLimitDecision(count ? used <= max : used < max, retry);
    }
}
