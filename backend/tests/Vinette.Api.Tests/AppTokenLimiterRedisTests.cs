using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>VIN-275 (N-03) against a real Redis: instances share one count for the limits of app tokens, and a Redis that is away is never read as "allowed".</summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class AppTokenLimiterRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string prefix = $"toklimit-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    private async Task<RedisAppTokenLimiter> NewInstanceAsync(string? connectionString = null)
    {
        var configuration = ConfigurationOptions.Parse(connectionString ?? redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 500;
        configuration.SyncTimeout = 500;
        configuration.AsyncTimeout = 500;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        return new RedisAppTokenLimiter(connection, Options.Create(new RedisOptions { KeyPrefix = prefix }));
    }

    [Fact]
    public async Task Two_Instances_Share_One_Limit_So_The_121st_Request_Of_A_Token_Is_Refused()
    {
        var one = await NewInstanceAsync();
        var two = await NewInstanceAsync();

        // 60 requests on each instance fit; the 121st, on either, does not.
        for (var i = 0; i < 60; i++)
        {
            Assert.True((await one.HitAsync("req", "tok-1", 120, Token)).Allowed);
            Assert.True((await two.HitAsync("req", "tok-1", 120, Token)).Allowed);
        }

        var refused = await two.HitAsync("req", "tok-1", 120, Token);
        Assert.False(refused.Allowed);
        Assert.InRange(refused.RetryAfterSeconds, 1, 60);
        Assert.False((await one.HitAsync("req", "tok-1", 120, Token)).Allowed);
        Assert.True((await one.HitAsync("req", "tok-2", 120, Token)).Allowed);
    }

    [Fact]
    public async Task Instances_Asking_At_Once_Let_Exactly_The_Limit_Through()
    {
        var instances = new[] { await NewInstanceAsync(), await NewInstanceAsync(), await NewInstanceAsync() };

        var answers = await Task.WhenAll(Enumerable.Range(0, 150).Select(n => instances[n % 3].HitAsync("req", "tok-1", 120, Token).AsTask()));

        Assert.Equal(120, answers.Count(a => a.Allowed));
    }

    [Fact]
    public async Task Looking_Does_Not_Count_And_Sees_What_The_Other_Instance_Counted()
    {
        var one = await NewInstanceAsync();
        var two = await NewInstanceAsync();
        Assert.True((await two.PeekAsync("fail", "203.0.113.7", 2, Token)).Allowed);
        Assert.True((await one.HitAsync("fail", "203.0.113.7", 2, Token)).Allowed);
        Assert.True((await one.HitAsync("fail", "203.0.113.7", 2, Token)).Allowed);

        Assert.False((await two.PeekAsync("fail", "203.0.113.7", 2, Token)).Allowed);
        Assert.False((await two.PeekAsync("fail", "203.0.113.7", 2, Token)).Allowed); // and still not counted: it did not climb to a third
    }

    [Fact]
    public async Task A_Counter_Lives_At_Most_A_Minute_And_Holds_No_Name()
    {
        var limiter = await NewInstanceAsync();
        _ = await limiter.HitAsync("pw", "alice@vinette.test", 5, Token);
        var database = connections[0].GetDatabase();
        var server = connections[0].GetServers()[0];

        var key = server.Keys(pattern: prefix + "tokrl:*").Single();

        Assert.DoesNotContain("alice", key.ToString(), StringComparison.Ordinal);
        var left = await database.KeyTimeToLiveAsync(key);
        Assert.NotNull(left);
        Assert.InRange(left.Value.TotalSeconds, 1, 60);
    }

    [Fact]
    public async Task Redis_Away_Is_Never_Read_As_Allowed()
    {
        var away = await NewInstanceAsync("127.0.0.1:1"); // nothing listens there

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(async () => await away.HitAsync("req", "tok-1", 120, Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(async () => await away.PeekAsync("fail", "203.0.113.7", 30, Token));
    }
}
