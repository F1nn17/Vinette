using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>
/// A lock on a name that holds across instances: one holder at a time, whoever the instance (ADR-0011). The lease is renewed while the holder works;
/// a holder that can no longer show it still holds the lock is told (<see cref="Lost"/>) and must not write (ADR-0014).
/// </summary>
public interface IDistributedLock
{
    /// <summary>Waits for the lock; dispose the result to let it go. Refused with <see cref="SharedStateUnavailableException"/> after <c>Shared:LockWait</c>.</summary>
    Task<ILockLease> AcquireAsync(string name, CancellationToken cancellationToken);
}

/// <summary>What a holder of a <see cref="IDistributedLock"/> keeps; disposing lets the lock go.</summary>
public interface ILockLease : IAsyncDisposable
{
    /// <summary>Cancelled when the lock can no longer be shown to be held (taken over after it ran out, or Redis could not be asked in time). Pass it to slow work.</summary>
    CancellationToken Lost { get; }

    /// <summary>
    /// Asks, right now, whether this holder still holds the lock, and renews it. Call it right before a write that the lock protects; it fails with
    /// <see cref="SharedStateUnavailableException"/> when the answer is no or cannot be had (the request ends with 503 and nothing is written).
    /// </summary>
    Task EnsureHeldAsync(CancellationToken cancellationToken);
}

/// <summary>For one instance: the callers already hold their own in-process locks, so this one holds nothing.</summary>
public sealed class NoDistributedLock : IDistributedLock
{
    public Task<ILockLease> AcquireAsync(string name, CancellationToken cancellationToken) => Task.FromResult<ILockLease>(Nothing.Instance);

    private sealed class Nothing : ILockLease
    {
        public static readonly Nothing Instance = new();

        public CancellationToken Lost => CancellationToken.None;

        public Task EnsureHeldAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="IDistributedLock"/> in Redis: <c>SET key token NX PX lease</c>, renewed every third of the lease by a script that extends the key only if it
/// still holds this holder's token; let go only if the key still holds the token (a lock that ran out and was taken by another is not deleted from under it).
/// When the key no longer holds the token, or Redis has not confirmed a renewal for the whole lease, <see cref="ILockLease.Lost"/> is cancelled.
/// Names are hashed, so no mailbox address is written to Redis.
/// </summary>
public sealed class RedisDistributedLock(IConnectionMultiplexer redis, IOptions<Configuration.RedisOptions> redisOptions, IOptions<SharedStateOptions> options, TimeProvider time) : IDistributedLock
{
    private const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;

    // 1 while the key still holds the token (and the lease is then extended), 0 once it does not.
    private const string RenewScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('PEXPIRE', KEYS[1], ARGV[2]) end
        return 0
        """;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(25);

    public async Task<ILockLease> AcquireAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var key = redisOptions.Value.KeyPrefix + "lock:" + RedisSessionStore.Digest(Vinette.Core.Mail.MailboxKey.Of(name));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var settings = options.Value;
        var started = time.GetTimestamp();
        try
        {
            var database = redis.GetDatabase();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var asked = time.GetTimestamp();
                if (await database.StringSetAsync(key, token, settings.LockLease, When.NotExists).ConfigureAwait(false))
                {
                    return new Held(database, key, token, settings.LockLease, time, asked);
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

    private sealed class Held : ILockLease
    {
        private readonly IDatabase database;
        private readonly string key;
        private readonly string token;
        private readonly TimeSpan lease;
        private readonly TimeProvider time;
        private readonly CancellationTokenSource lost = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Task renewing;
        private long confirmedAt; // when the last question that Redis answered "yours" was asked (the lease runs from then, at the latest)
        private int done;

        public Held(IDatabase database, string key, string token, TimeSpan lease, TimeProvider time, long asked)
        {
            this.database = database;
            this.key = key;
            this.token = token;
            this.lease = lease;
            this.time = time;
            confirmedAt = asked;
            renewing = Task.Run(RenewLoopAsync);
        }

        public CancellationToken Lost => lost.Token;

        public async Task EnsureHeldAsync(CancellationToken cancellationToken)
        {
            if (lost.IsCancellationRequested)
            {
                throw new SharedStateUnavailableException("The lock was lost; nothing is written.");
            }

            try
            {
                if (!await RenewAsync().WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new SharedStateUnavailableException("The lock was lost; nothing is written.");
                }
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                throw new SharedStateUnavailableException("The lock could not be confirmed; nothing is written.", exception);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
            {
                return;
            }

            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await renewing.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // stopped
            }

            try
            {
                _ = await database.ScriptEvaluateAsync(ReleaseScript, [(RedisKey)key], [(RedisValue)token]).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                // The lease runs out by itself.
            }
            finally
            {
                stop.Dispose();
                lost.Dispose();
            }
        }

        private async Task<bool> RenewAsync()
        {
            var asked = time.GetTimestamp();
            var mine = (long)await database.ScriptEvaluateAsync(RenewScript, [(RedisKey)key], [(RedisValue)token, (RedisValue)(long)lease.TotalMilliseconds]).ConfigureAwait(false) == 1;
            if (mine)
            {
                Volatile.Write(ref confirmedAt, asked);
            }
            else
            {
                Lose();
            }

            return mine;
        }

        private void Lose()
        {
            try
            {
                lost.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // already let go
            }
        }

        private async Task RenewLoopAsync()
        {
            var period = lease / 3;
            using var timer = new PeriodicTimer(period, time);
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                {
                    try
                    {
                        if (!await RenewAsync().ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                    catch (Exception exception) when (exception is RedisException or TimeoutException)
                    {
                        // Cannot ask: the lease may still hold, until it would have run out without a renewal.
                        if (time.GetElapsedTime(Volatile.Read(ref confirmedAt)) >= lease - period)
                        {
                            Lose();
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // stopped
            }
        }
    }
}
