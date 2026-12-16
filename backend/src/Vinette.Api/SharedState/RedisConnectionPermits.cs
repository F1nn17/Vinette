using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Mail;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="IConnectionPermits"/> in Redis (ADR-0021): a sorted set per pool whose members are the permits and whose scores are when each runs out.
/// Taking a place first drops the permits that have run out, then adds one if fewer than the limit remain, all in one script on Redis's own clock.
/// A permit is renewed every third of <c>Shared:LockLease</c> while its connection is open; an instance that dies leaves permits that run out by themselves,
/// so its places come back within one lease. A renewal puts a permit back even if it had run out (the connection is open, so it counts).
/// Permits are random tokens: no mailbox address is written to Redis. When Redis cannot be asked, no new connection is allowed (fail closed).
/// </summary>
public sealed class RedisConnectionPermits : IConnectionPermits, IAsyncDisposable
{
    // KEYS[1] pool; ARGV: token, limit, lease ms. Redis's clock, so instances need not agree on time.
    private const string AcquireScript = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now)
        if redis.call('ZCARD', KEYS[1]) < tonumber(ARGV[2]) then
          redis.call('ZADD', KEYS[1], now + tonumber(ARGV[3]), ARGV[1])
          redis.call('PEXPIRE', KEYS[1], tonumber(ARGV[3]) * 2)
          return 1
        end
        return 0
        """;

    // KEYS[1] pool; ARGV: lease ms, tokens...
    private const string RenewScript = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        for i = 2, #ARGV do
          redis.call('ZADD', KEYS[1], now + tonumber(ARGV[1]), ARGV[i])
        end
        redis.call('PEXPIRE', KEYS[1], tonumber(ARGV[1]) * 2)
        return #ARGV - 1
        """;

    private readonly IConnectionMultiplexer redis;
    private readonly string prefix;
    private readonly TimeSpan lease;
    private readonly ConcurrentDictionary<string, Held> held = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private readonly Task renewing;

    public RedisConnectionPermits(IConnectionMultiplexer redis, IOptions<Configuration.RedisOptions> redisOptions, IOptions<SharedStateOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(redisOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        this.redis = redis;
        prefix = redisOptions.Value.KeyPrefix + "permits:";
        lease = options.Value.LockLease;
        renewing = Task.Run(() => RenewLoopAsync(time));
    }

    internal RedisKey KeyOf(string pool) => prefix + pool;

    /// <summary>Permits this instance holds now (for tests and metrics).</summary>
    public int HeldCount => held.Count;

    public async Task<IDisposable?> TryAcquireAsync(string pool, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(pool);
        cancellationToken.ThrowIfCancellationRequested();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var key = prefix + pool;
        try
        {
            var granted = (long)await redis.GetDatabase()
                .ScriptEvaluateAsync(AcquireScript, [(RedisKey)key], [(RedisValue)token, (RedisValue)limit, (RedisValue)(long)lease.TotalMilliseconds])
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false) == 1;
            if (!granted)
            {
                return null;
            }
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new ConnectionPermitsUnavailableException("The shared count of mail connections is not reachable.", exception);
        }

        var permit = new Held(this, key, token);
        _ = held.TryAdd(token, permit);
        return permit;
    }

    /// <summary>Test hook: the instance dies without letting anything go (renewals stop, permits stay in Redis until they run out).</summary>
    internal async Task StopRenewingAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await renewing.ConfigureAwait(false);
        held.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await renewing.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopped
        }

        foreach (var permit in held.Values)
        {
            permit.Dispose();
        }

        stop.Dispose();
    }

    private async Task RenewLoopAsync(TimeProvider time)
    {
        using var timer = new PeriodicTimer(lease / 3, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                foreach (var pool in held.Values.GroupBy(permit => permit.Key).ToList())
                {
                    try
                    {
                        RedisValue[] arguments = [(RedisValue)(long)lease.TotalMilliseconds, .. pool.Select(permit => (RedisValue)permit.Token)];
                        _ = await redis.GetDatabase().ScriptEvaluateAsync(RenewScript, [(RedisKey)pool.Key], arguments).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is RedisException or TimeoutException)
                    {
                        // Redis is away: the permits stay as they are and the next tick puts them back; new connections are refused meanwhile.
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    private sealed class Held(RedisConnectionPermits owner, string key, string token) : IDisposable
    {
        private int done;

        public string Key { get; } = key;

        public string Token { get; } = token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
            {
                return;
            }

            _ = owner.held.TryRemove(Token, out _);
            try
            {
                // Nobody waits for the answer; a place that is not given back here runs out by itself.
                _ = owner.redis.GetDatabase().SortedSetRemove(Key, Token, CommandFlags.FireAndForget);
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                // runs out by itself
            }
        }
    }
}
