using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Scheduling;

/// <summary>
/// <see cref="IScheduledMailClaims"/> in Redis (VIN-285, ADR-0009, ADR-0032), for the queue that is in Redis too. A claim is the key <c>{prefix}scheduled:claim:{id}</c> holding a random token of
/// the holder, made with <c>SET NX PX</c> (one winner among those who try at once) and kept alive by the holder at a third of the lease by a script that renews it only if the token is still its
/// own. The end of a claim is the expiry of the key, counted by <b>Redis</b>, so the clocks of the instances do not matter (the file claims needed them to agree). Whoever finds the key gone or
/// holding another token is not the holder; <see cref="IScheduledMailClaim.IsHeld"/> asks Redis every time. A holder that stalled longer than the lease finds that out there and stands aside,
/// and what it would still have written is refused by the revision of the message (ADR-0016) all the same. The numbering of the file claims (ADR-0009) is not needed: a token is never used
/// twice, so a stalled holder cannot mistake its successor's claim for its own.
/// </summary>
public sealed partial class RedisScheduledMailClaims : IScheduledMailClaims
{
    // KEYS[1]: the claim. ARGV[1]: the token; ARGV[2]: the lease in ms. Renews only a claim that is still the caller's.
    private const string RenewScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('PEXPIRE', KEYS[1], ARGV[2]) end
        return 0
        """;

    // Gives a claim back only if it is still the caller's.
    private const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedId();

    private readonly IConnectionMultiplexer redis;
    private readonly string prefix;
    private readonly TimeSpan lease;
    private readonly TimeProvider time;

    public RedisScheduledMailClaims(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions, IOptions<SchedulingOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(redisOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        this.redis = redis;
        prefix = redisOptions.Value.KeyPrefix + "scheduled:claim:";
        lease = options.Value.ClaimLease;
        this.time = time;
    }

    public async Task<IScheduledMailClaim?> TryClaimAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        cancellationToken.ThrowIfCancellationRequested();
        var token = Guid.NewGuid().ToString("N");
        try
        {
            return await redis.GetDatabase().StringSetAsync(prefix + id, token, lease, When.NotExists).ConfigureAwait(false) ? new Held(this, id, token) : null;
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    public async Task<bool> IsClaimedAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await redis.GetDatabase().KeyExistsAsync(prefix + id, CommandFlags.DemandMaster).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    public async Task ForgetAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _ = await redis.GetDatabase().KeyDeleteAsync(prefix + id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    /// <summary>A claim has an end of life of its own: there is nothing to sweep.</summary>
    public Task<int> SweepOrphansAsync(CancellationToken cancellationToken) => Task.FromResult(0);

    private static void RequireId(string id)
    {
        if (!WellFormedId().IsMatch(id))
        {
            throw new ArgumentException("Not a message id.", nameof(id));
        }
    }

    private sealed class Held : IScheduledMailClaim
    {
        private readonly RedisScheduledMailClaims owner;
        private readonly string key;
        private readonly string token;
        private readonly ITimer renewal;
        private volatile bool held = true;

        public Held(RedisScheduledMailClaims owner, string id, string token)
        {
            this.owner = owner;
            key = owner.prefix + id;
            this.token = token;
            var every = owner.lease / 3;
            renewal = owner.time.CreateTimer(_ => _ = RenewAsync(), null, every, every);
        }

        // Asked from Redis every time, not from a flag the timer keeps: a process that was stopped for longer than the lease has not run its timer, and must still find out that the claim
        // is no longer its own. Redis away: not the sole holder as far as anybody can prove.
        public bool IsHeld
        {
            get
            {
                if (!held)
                {
                    return false;
                }

                try
                {
                    var current = owner.redis.GetDatabase().StringGet(key, CommandFlags.DemandMaster);
                    if (current.IsNull || (string?)current != token)
                    {
                        held = false; // it ran out or somebody else has it: final
                        return false;
                    }

                    return true;
                }
                catch (Exception exception) when (exception is RedisException or TimeoutException)
                {
                    return false;
                }
            }
        }

        private async Task RenewAsync()
        {
            if (!held)
            {
                return;
            }

            try
            {
                if ((long)await owner.redis.GetDatabase().ScriptEvaluateAsync(RenewScript, [key], [token, (long)owner.lease.TotalMilliseconds], CommandFlags.DemandMaster).ConfigureAwait(false) == 0)
                {
                    held = false; // the claim is not ours any more
                }
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                // Redis is away this moment: try again at the next third of the lease.
                _ = exception;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await renewal.DisposeAsync().ConfigureAwait(false);
            if (held)
            {
                held = false;
                try
                {
                    _ = await owner.redis.GetDatabase().ScriptEvaluateAsync(ReleaseScript, [key], [token], CommandFlags.DemandMaster).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is RedisException or TimeoutException)
                {
                    // Left as it is: the lease runs out by itself.
                    _ = exception;
                }
            }
        }
    }
}
