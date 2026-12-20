using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>VIN-286 against a real Redis: several "instances" (each its own connection) share one queue, and the queue outlives a restart.</summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class NotificationQueueRedisTests(RedisFixture redis) : NotificationQueueContract, IAsyncLifetime
{
    private readonly string prefix = $"queue-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    protected override async ValueTask<INotificationCursors> NewInstanceAsync()
    {
        var configuration = ConfigurationOptions.Parse(redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 2000;
        configuration.SyncTimeout = 2000;
        configuration.AsyncTimeout = 2000;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        return new RedisNotificationCursors(connection, Options.Create(new RedisOptions { KeyPrefix = prefix }));
    }

    [Fact]
    public async Task The_Queue_Outlives_A_Restart_And_Has_A_Lifetime_And_No_Address_In_Its_Keys()
    {
        var before = await NewInstanceAsync();
        await before.StartAsync("someone@example.org:token", Start, Token);
        var now = DateTimeOffset.UtcNow;
        _ = await before.EnqueueAsync("someone@example.org:token", Start, [new QueuedNotification(5, 0, now.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds())], 10, now, Token);

        var after = await NewInstanceAsync(); // a new process, a new connection
        var claim = await after.ClaimAsync("someone@example.org:token", Start.Stamp, DateTimeOffset.UtcNow.AddSeconds(1), TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), 10, Token);

        Assert.Equal(5u, Assert.Single(claim!.Events).Uid);
        var server = connections[0].GetServer(connections[0].GetEndPoints()[0]);
        var keys = server.Keys(pattern: prefix + "notify:*").ToArray();
        Assert.True(keys.Length >= 2);
        foreach (var key in keys)
        {
            Assert.DoesNotContain("someone", key.ToString(), StringComparison.Ordinal);
            Assert.True(await connections[0].GetDatabase().KeyTimeToLiveAsync(key) > TimeSpan.FromDays(300));
        }
    }

    [Fact]
    public async Task With_Redis_Away_The_Answer_Is_An_Error_Not_A_Guess()
    {
        var configuration = ConfigurationOptions.Parse("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300");
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        var gone = new RedisNotificationCursors(connection, Options.Create(new RedisOptions { KeyPrefix = prefix }));

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.EnqueueAsync(Key, Start, [new QueuedNotification(1, 0, 1, 1)], 10, DateTimeOffset.UtcNow, Token).AsTask());
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.ClaimAsync(Key, Start.Stamp, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), 10, Token).AsTask());
    }
}
