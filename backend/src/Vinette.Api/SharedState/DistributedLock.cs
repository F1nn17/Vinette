using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>A lock on a name that holds across instances: one holder at a time, whoever the instance (ADR-0011).</summary>
public interface IDistributedLock
{
    /// <summary>Waits for the lock; dispose the result to let it go. Refused with <see cref="SharedStateUnavailableException"/> after <c>Shared:LockWait</c>.</summary>
    Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken cancellationToken);
}

/// <summary>For one instance: the callers already hold their own in-process locks, so this one holds nothing.</summary>
public sealed class NoDistributedLock : IDistributedLock
{
    public Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken cancellationToken) => Task.FromResult<IAsyncDisposable>(Nothing.Instance);

    private sealed class Nothing : IAsyncDisposable
    {
        public static readonly Nothing Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="IDistributedLock"/> in Redis: <c>SET key token NX PX lease</c>; let go only if the key still holds this holder's token (a lock that ran out
/// and was taken by another is not deleted from under it). Names are hashed, so no mailbox address is written to Redis.
/// </summary>
public sealed class RedisDistributedLock(IConnectionMultiplexer redis, IOptions<Configuration.RedisOptions> redisOptions, IOptions<SharedStateOptions> options, TimeProvider time) : IDistributedLock
{
    private const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);

    public async Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var key = redisOptions.Value.KeyPrefix + "lock:" + RedisSessionStore.Digest(name.ToLowerInvariant());
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var settings = options.Value;
        var started = time.GetTimestamp();
        try
        {
            var database = redis.GetDatabase();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await database.StringSetAsync(key, token, settings.LockLease, When.NotExists).ConfigureAwait(false))
                {
                    return new Held(database, key, token);
                }

                if (time.GetElapsedTime(started) >= settings.LockWait)
                {
                    throw new SharedStateUnavailableException("A lock held by another instance did not come free in time.");
                }

                await Task.Delay(Poll, time, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    private sealed class Held(IDatabase database, string key, string token) : IAsyncDisposable
    {
        private int done;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
            {
                return;
            }

            try
            {
                _ = await database.ScriptEvaluateAsync(ReleaseScript, [(RedisKey)key], [(RedisValue)token]).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                // The lease runs out by itself.
            }
        }
    }
}
