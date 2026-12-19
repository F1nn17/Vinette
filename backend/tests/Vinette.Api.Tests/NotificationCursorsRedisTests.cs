using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>VIN-255 against a real Redis: several "instances" share one position, and it outlives a restart.</summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class NotificationCursorsRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly NotificationCursor Start = new(Stamp: 100, Validity: 7, Uid: 10);

    private readonly string prefix = $"notify-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    private async Task<RedisNotificationCursors> NewInstanceAsync(string? connectionString = null)
    {
        var configuration = ConfigurationOptions.Parse(connectionString ?? redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 500;
        configuration.SyncTimeout = 500;
        configuration.AsyncTimeout = 500;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        return new RedisNotificationCursors(connection, Options.Create(new RedisOptions { KeyPrefix = prefix }));
    }

    [Fact]
    public async Task Of_Several_Instances_Asking_At_Once_Exactly_One_Moves_The_Position()
    {
        var instances = new[] { await NewInstanceAsync(), await NewInstanceAsync(), await NewInstanceAsync() };
        await instances[0].StartAsync("token-1", Start, Token);

        var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(n => instances[n % 3].AdvanceAsync("token-1", Start, 11, Token).AsTask()));

        Assert.Equal(1, answers.Count(a => a));
        Assert.Equal(Start with { Uid = 11 }, await instances[1].GetAsync("token-1", Token));
    }

    [Fact]
    public async Task The_Position_Outlives_A_Restart()
    {
        var before = await NewInstanceAsync();
        await before.StartAsync("token-1", Start, Token);
        _ = await before.AdvanceAsync("token-1", Start, 14, Token);

        var after = await NewInstanceAsync(); // a new process, a new connection

        Assert.Equal(Start with { Uid = 14 }, await after.GetAsync("token-1", Token));
        await after.StartAsync("token-1", Start with { Uid = 99 }, Token); // the first look after the restart does not reset it
        Assert.Equal(14u, (await after.GetAsync("token-1", Token))!.Value.Uid);
    }

    [Fact]
    public async Task A_New_Webhook_Or_New_Numbering_Starts_Afresh_And_Forgotten_Is_Gone()
    {
        var instance = await NewInstanceAsync();
        await instance.StartAsync("token-1", Start, Token);

        await instance.StartAsync("token-1", Start with { Stamp = 200, Uid = 3 }, Token);
        Assert.Equal(new NotificationCursor(200, 7, 3), await instance.GetAsync("token-1", Token));
        await instance.StartAsync("token-1", new NotificationCursor(200, 8, 1), Token);
        Assert.Equal(new NotificationCursor(200, 8, 1), await instance.GetAsync("token-1", Token));

        await instance.ForgetAsync("token-1", Token);
        Assert.Null(await instance.GetAsync("token-1", Token));
        Assert.False(await instance.AdvanceAsync("token-1", new NotificationCursor(200, 8, 1), 2, Token));
    }

    [Fact]
    public async Task The_Key_Does_Not_Contain_The_Token_And_Has_A_Lifetime()
    {
        var instance = await NewInstanceAsync();
        await instance.StartAsync("someone@example.org:token", Start, Token);

        var database = connections[0].GetDatabase();
        var keys = connections[0].GetServer(connections[0].GetEndPoints()[0]).Keys(pattern: prefix + "notify:*").ToArray();

        var key = Assert.Single(keys);
        Assert.DoesNotContain("someone", key.ToString(), StringComparison.Ordinal);
        var ttl = await database.KeyTimeToLiveAsync(key);
        Assert.NotNull(ttl);
        Assert.True(ttl > TimeSpan.FromDays(300));
    }

    [Fact]
    public async Task With_Redis_Away_The_Answer_Is_An_Error_Not_A_Guess()
    {
        var gone = await NewInstanceAsync("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300");

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.AdvanceAsync("token-1", Start, 11, Token).AsTask());
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.GetAsync("token-1", Token).AsTask());
    }
}
