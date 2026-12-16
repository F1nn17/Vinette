using System.Globalization;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Api.Security;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="ILoginAttempts"/> in Redis, so that every instance counts the same failures (ADR-0011): the same rules as <see cref="LoginAttemptTracker"/>
/// (a lock after the allowed failures, doubling from a minute up to the longest lock, forgotten after the window), each step one Lua script on the
/// server's own clock. Keys are hashes of the mailbox and the address, never the values themselves. A Redis that cannot be reached refuses the sign-in
/// (<see cref="SharedStateUnavailableException"/>): a limit that opens when the store is away is no limit.
/// </summary>
public sealed class RedisLoginAttempts(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions, IOptions<LoginRateLimitOptions> options) : ILoginAttempts
{
    // KEYS[1]: the counter; ARGV: allowed failures, window ms, longest lock ms.
    private const string RegisterScript = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        local f = tonumber(redis.call('HGET', KEYS[1], 'f') or '0')
        local last = tonumber(redis.call('HGET', KEYS[1], 'l') or '0')
        local blocked = tonumber(redis.call('HGET', KEYS[1], 'b') or '0')
        local allowed = tonumber(ARGV[1])
        local window = tonumber(ARGV[2])
        if now - math.max(last, blocked) > window then f = 0 end
        f = f + 1
        last = now
        if f >= allowed then
          local doublings = math.min(f - allowed, 20)
          blocked = now + math.min(60000 * 2 ^ doublings, tonumber(ARGV[3]))
        end
        redis.call('HSET', KEYS[1], 'f', string.format('%d', f), 'l', string.format('%.0f', last), 'b', string.format('%.0f', blocked))
        redis.call('PEXPIRE', KEYS[1], string.format('%.0f', math.max(math.max(last, blocked) + window - now, 1)))
        return 1
        """;

    // KEYS: the counters; returns the longest lock still to run, in ms.
    private const string RetryScript = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        local wait = 0
        for i = 1, #KEYS do
          local blocked = tonumber(redis.call('HGET', KEYS[i], 'b') or '0')
          if blocked - now > wait then wait = blocked - now end
        end
        return string.format('%.0f', wait)
        """;

    private string Key(string name) => redisOptions.Value.KeyPrefix + "login:" + RedisSessionStore.Digest(name);

    public async ValueTask<TimeSpan?> GetRetryAfterAsync(string address, string? clientIp, CancellationToken cancellationToken, bool knownDevice = false)
    {
        var keys = LoginAttemptTracker.Keys(address, clientIp, knownDevice).Select(k => (RedisKey)Key(k)).ToArray();
        var wait = await RunAsync(db => db.ScriptEvaluateAsync(RetryScript, keys)).ConfigureAwait(false);
        var milliseconds = long.Parse((string)wait!, CultureInfo.InvariantCulture);
        if (milliseconds <= 0)
        {
            return null;
        }

        AppMetrics.LoginTurnedAway();
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    public async ValueTask RegisterFailureAsync(string address, string? clientIp, CancellationToken cancellationToken)
    {
        AppMetrics.LoginFailed();
        var settings = options.Value;
        if (clientIp is null)
        {
            // Nobody to tell the guesser from the owner: the mailbox is counted as a whole, with the strict number.
            await RegisterAsync(LoginAttemptTracker.AccountKey(address), settings.MaxFailuresPerAccount, settings).ConfigureAwait(false);
            return;
        }

        await RegisterAsync(LoginAttemptTracker.PairKey(address, clientIp), settings.MaxFailuresPerAccount, settings).ConfigureAwait(false);
        await RegisterAsync(LoginAttemptTracker.AccountKey(address), settings.MaxFailuresAcrossClients, settings).ConfigureAwait(false);
        await RegisterAsync(LoginAttemptTracker.IpKey(clientIp), settings.MaxFailuresPerIp, settings).ConfigureAwait(false);
    }

    public async ValueTask RegisterSuccessAsync(string address, string? clientIp, CancellationToken cancellationToken)
    {
        var keys = new List<RedisKey> { Key(LoginAttemptTracker.AccountKey(address)) };
        if (clientIp is not null)
        {
            keys.Add(Key(LoginAttemptTracker.PairKey(address, clientIp)));
        }

        _ = await RunAsync(db => db.KeyDeleteAsync([.. keys])).ConfigureAwait(false);
    }

    private async Task RegisterAsync(string name, int allowed, LoginRateLimitOptions settings) =>
        _ = await RunAsync(db => db.ScriptEvaluateAsync(
            RegisterScript,
            [(RedisKey)Key(name)],
            [allowed, (long)settings.Window.TotalMilliseconds, (long)settings.MaxLockout.TotalMilliseconds])).ConfigureAwait(false);

    private async Task<T> RunAsync<T>(Func<IDatabase, Task<T>> action)
    {
        try
        {
            return await action(redis.GetDatabase()).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }
}
