using System.Diagnostics;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// The claim "the application survives the loss of the Redis master" (ADR-0021), against a real Redis Sentinel set-up: a master, a replica and
/// three sentinels. The application's own connection code is used (the connection string names the sentinels and the service), the master is shut
/// down, and the shared state must come back by itself, with the guarantees of ADR-0014 intact.
/// </summary>
[Integration]
public sealed class RedisFailoverTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(6);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Instance : IAsyncDisposable
    {
        private readonly ConnectionMultiplexer connection;

        public Instance(string connectionString, string prefix)
        {
            var redis = new RedisOptions { ConnectionString = connectionString, KeyPrefix = prefix };
            connection = SessionServices.ConnectRedis(redis);
            var shared = Options.Create(new SharedStateOptions { Store = SharedStoreKind.Redis, LockWait = TimeSpan.FromSeconds(3), LockLease = Lease });
            Locks = new RedisDistributedLock(connection, Options.Create(redis), shared, TimeProvider.System);
            Permits = new RedisConnectionPermits(connection, Options.Create(redis), shared, TimeProvider.System);
        }

        public RedisDistributedLock Locks { get; }

        public RedisConnectionPermits Permits { get; }

        public IDatabase Database => connection.GetDatabase();

        public async ValueTask DisposeAsync()
        {
            await Permits.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private static async Task<TimeSpan> UntilWorkingAsync(Instance instance, string probe)
    {
        var started = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        while (true)
        {
            try
            {
                await using var lease = await instance.Locks.AcquireAsync(probe, timeout.Token);
                return started.Elapsed;
            }
            catch (SharedStateUnavailableException)
            {
                await Task.Delay(250, timeout.Token);
            }
        }
    }

    [Fact]
    public async Task After_The_Master_Is_Lost_The_Shared_State_Comes_Back_By_Itself()
    {
        await using var cluster = await RedisSentinelCluster.StartAsync(Token);
        await using var instance = new Instance(cluster.ConnectionString, $"failover-{Guid.NewGuid():N}:");
        var before = await cluster.MasterPortAsync(Token);
        await using var held = await instance.Locks.AcquireAsync("mailbox", Token);
        var permits = new[]
        {
            await instance.Permits.TryAcquireAsync(ConnectionPools.Commands, 3, Token),
            await instance.Permits.TryAcquireAsync(ConnectionPools.Commands, 3, Token),
        };
        Assert.All(permits, Assert.NotNull);
        await Task.Delay(500, Token); // let the replica catch up

        await cluster.KillMasterAsync(Token);

        var recovered = await UntilWorkingAsync(instance, "after");
        output.WriteLine($"Locks work again {recovered.TotalSeconds:F1} s after the master was lost.");
        Assert.NotEqual(before, await cluster.MasterPortAsync(Token));
        Assert.True(recovered < TimeSpan.FromSeconds(60));

        // The permits are counted again (copied by the replica, or put back by the next renewal), so the limit still holds.
        await UntilAsync(async () => await instance.Database.SortedSetLengthAsync(instance.Permits.KeyOf(ConnectionPools.Commands)) == 2);
        var third = await instance.Permits.TryAcquireAsync(ConnectionPools.Commands, 3, Token);
        Assert.NotNull(third);
        Assert.Null(await instance.Permits.TryAcquireAsync(ConnectionPools.Commands, 3, Token));

        // The lock taken before the failure: still ours, or told lost; and never two holders at once.
        var stillHeld = await IsHeldAsync(held);
        output.WriteLine($"The lock taken before the failure is {(stillHeld ? "still held" : "reported lost")}.");
        if (!stillHeld)
        {
            await using var other = await instance.Locks.AcquireAsync("mailbox", Token); // free for others only because the old holder was told
        }
        else
        {
            _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(async () =>
            {
                using var shortWait = CancellationTokenSource.CreateLinkedTokenSource(Token);
                await using var intruder = await instance.Locks.AcquireAsync("mailbox", shortWait.Token);
            });
        }

        third.Dispose();
        foreach (var permit in permits)
        {
            permit!.Dispose();
        }
    }

    [Fact]
    public async Task While_There_Is_No_Master_Nothing_Is_Granted_And_Calls_Do_Not_Hang()
    {
        await using var cluster = await RedisSentinelCluster.StartAsync(Token);
        await using var instance = new Instance(cluster.ConnectionString, $"failover-{Guid.NewGuid():N}:");
        await using var held = await instance.Locks.AcquireAsync("mailbox", Token);
        await Task.Delay(500, Token);
        var longest = TimeSpan.Zero;
        var refused = 0;
        var wrongly = 0;

        await cluster.KillMasterAsync(Token);
        var window = Stopwatch.StartNew();
        while (window.Elapsed < TimeSpan.FromSeconds(20))
        {
            var call = Stopwatch.StartNew();
            try
            {
                using var shortWait = CancellationTokenSource.CreateLinkedTokenSource(Token);
                shortWait.CancelAfter(TimeSpan.FromSeconds(10));
                _ = await instance.Permits.TryAcquireAsync(ConnectionPools.Commands, 1000, shortWait.Token);
            }
            catch (ConnectionPermitsUnavailableException)
            {
                refused++;
            }
            catch (OperationCanceledException)
            {
                wrongly++; // hung until the test gave up
            }

            longest = TimeSpan.FromTicks(Math.Max(longest.Ticks, call.Elapsed.Ticks));
            await Task.Delay(200, Token);
        }

        output.WriteLine($"Refused {refused} times during the loss; the longest call took {longest.TotalSeconds:F1} s.");
        Assert.True(refused > 0, "the loss of the master was not noticed at all");
        Assert.Equal(0, wrongly);
        Assert.True(longest < TimeSpan.FromSeconds(8), $"a call took {longest}");
    }

    private static async Task<bool> IsHeldAsync(ILockLease lease)
    {
        try
        {
            await lease.EnsureHeldAsync(Token);
            return true;
        }
        catch (SharedStateUnavailableException)
        {
            return false;
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            await Task.Delay(200, timeout.Token);
        }
    }
}
