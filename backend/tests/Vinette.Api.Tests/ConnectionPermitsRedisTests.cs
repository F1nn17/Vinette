using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>ADR-0021 against a real Redis: several "instances" share one count of mail connections.</summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class ConnectionPermitsRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string prefix = $"permits-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];
    private readonly List<RedisConnectionPermits> instances = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in instances)
        {
            await instance.DisposeAsync();
        }

        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    private async Task<RedisConnectionPermits> NewInstanceAsync(TimeSpan? lease = null, string? connectionString = null)
    {
        var configuration = ConfigurationOptions.Parse(connectionString ?? redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 500;
        configuration.SyncTimeout = 500;
        configuration.AsyncTimeout = 500;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        var instance = new RedisConnectionPermits(
            connection,
            Options.Create(new RedisOptions { KeyPrefix = prefix }),
            Options.Create(new SharedStateOptions { Store = SharedStoreKind.Redis, LockLease = lease ?? TimeSpan.FromSeconds(30) }),
            TimeProvider.System);
        instances.Add(instance);
        return instance;
    }

    private async Task<long> StoredAsync(string pool) => await connections[0].GetDatabase().SortedSetLengthAsync(prefix + "permits:" + pool);

    [Fact]
    public async Task Instances_That_Ask_At_Once_Never_Take_More_Than_The_Limit()
    {
        var instances = new[] { await NewInstanceAsync(), await NewInstanceAsync(), await NewInstanceAsync() };

        var answers = await Task.WhenAll(Enumerable.Range(0, 60)
            .Select(n => instances[n % 3].TryAcquireAsync(ConnectionPools.Commands, 10, Token)));

        Assert.Equal(10, answers.Count(answer => answer is not null));
        Assert.Equal(10, await StoredAsync(ConnectionPools.Commands));
    }

    [Fact]
    public async Task A_Place_Given_Back_By_One_Instance_Is_Taken_By_Another()
    {
        var first = await NewInstanceAsync();
        var second = await NewInstanceAsync();
        var held = await first.TryAcquireAsync(ConnectionPools.Commands, 1, Token);
        Assert.NotNull(held);
        Assert.Null(await second.TryAcquireAsync(ConnectionPools.Commands, 1, Token));

        held.Dispose();
        held.Dispose(); // twice is harmless

        await UntilAsync(async () => await second.TryAcquireAsync(ConnectionPools.Commands, 1, Token) is not null);
    }

    [Fact]
    public async Task Pools_Count_Separately()
    {
        var instance = await NewInstanceAsync();
        Assert.NotNull(await instance.TryAcquireAsync(ConnectionPools.Commands, 1, Token));

        Assert.NotNull(await instance.TryAcquireAsync(ConnectionPools.Watching, 1, Token));
        Assert.Null(await instance.TryAcquireAsync(ConnectionPools.Commands, 1, Token));
    }

    [Fact]
    public async Task The_Places_Of_An_Instance_That_Died_Come_Back_After_A_Lease()
    {
        var dying = await NewInstanceAsync(TimeSpan.FromSeconds(1.5));
        var survivor = await NewInstanceAsync(TimeSpan.FromSeconds(1.5));
        Assert.NotNull(await dying.TryAcquireAsync(ConnectionPools.Commands, 2, Token));
        Assert.NotNull(await dying.TryAcquireAsync(ConnectionPools.Commands, 2, Token));
        Assert.Null(await survivor.TryAcquireAsync(ConnectionPools.Commands, 2, Token));

        await dying.StopRenewingAsync();

        await UntilAsync(async () => await survivor.TryAcquireAsync(ConnectionPools.Commands, 2, Token) is not null);
    }

    [Fact]
    public async Task A_Live_Instance_Keeps_Its_Places_Past_The_Lease()
    {
        var holder = await NewInstanceAsync(TimeSpan.FromSeconds(1.5));
        var other = await NewInstanceAsync(TimeSpan.FromSeconds(1.5));
        var held = await holder.TryAcquireAsync(ConnectionPools.Commands, 1, Token);
        Assert.NotNull(held);

        await Task.Delay(TimeSpan.FromSeconds(4), Token); // longer than two leases

        Assert.Null(await other.TryAcquireAsync(ConnectionPools.Commands, 1, Token));
        held.Dispose();
    }

    [Fact]
    public async Task A_Place_That_Ran_Out_While_Redis_Lost_It_Is_Counted_Again_By_The_Next_Renewal()
    {
        var holder = await NewInstanceAsync(TimeSpan.FromSeconds(1.5));
        var other = await NewInstanceAsync(TimeSpan.FromSeconds(1.5));
        var held = await holder.TryAcquireAsync(ConnectionPools.Commands, 1, Token);
        Assert.NotNull(held);
        _ = await connections[0].GetDatabase().KeyDeleteAsync(prefix + "permits:" + ConnectionPools.Commands); // Redis lost its data (a failover to a replica that was behind)

        await UntilAsync(async () => await StoredAsync(ConnectionPools.Commands) == 1);

        Assert.Null(await other.TryAcquireAsync(ConnectionPools.Commands, 1, Token));
    }

    [Fact]
    public async Task With_Redis_Away_No_Place_Is_Given()
    {
        var gone = await NewInstanceAsync(connectionString: "127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300");

        _ = await Assert.ThrowsAsync<ConnectionPermitsUnavailableException>(() => gone.TryAcquireAsync(ConnectionPools.Commands, 10, Token));
    }

    [Fact]
    public async Task The_Keys_Hold_Random_Tokens_And_No_Mailbox_Address()
    {
        var instance = await NewInstanceAsync();
        _ = await instance.TryAcquireAsync(ConnectionPools.Commands, 5, Token);

        var members = await connections[0].GetDatabase().SortedSetRangeByRankAsync(prefix + "permits:" + ConnectionPools.Commands);

        var member = Assert.Single(members);
        Assert.Matches("^[0-9A-F]{32}$", member.ToString());
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!await condition())
        {
            await Task.Delay(100, timeout.Token);
        }
    }
}
