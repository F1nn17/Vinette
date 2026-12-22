using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>VIN-294 against a real Redis: instances share one count per name and window, the window is the one asked for, and a Redis that is away is never read as "no hits".</summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class SharedCounterRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string prefix = $"counter-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }
    }

    private async Task<RedisSharedCounter> NewInstanceAsync(string? connectionString = null)
    {
        var configuration = ConfigurationOptions.Parse(connectionString ?? redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 500;
        configuration.SyncTimeout = 500;
        configuration.AsyncTimeout = 500;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        return new RedisSharedCounter(connection, Options.Create(new RedisOptions { KeyPrefix = prefix }));
    }

    [Fact]
    public async Task Two_Instances_Count_Into_The_Same_Window()
    {
        var one = await NewInstanceAsync();
        var two = await NewInstanceAsync();
        var minute = TimeSpan.FromMinutes(1);

        Assert.Equal(1, (await one.HitAsync("req", "a", minute, Token)).Count);
        Assert.Equal(2, (await two.HitAsync("req", "a", minute, Token)).Count);
        Assert.Equal(2, (await one.PeekAsync("req", "a", minute, Token)).Count); // looking does not count
        Assert.Equal(1, (await one.HitAsync("req", "b", minute, Token)).Count);
        Assert.Equal(1, (await one.HitAsync("fail", "a", minute, Token)).Count);
    }

    [Fact]
    public async Task Hits_Made_At_Once_Are_All_Counted()
    {
        var instances = new[] { await NewInstanceAsync(), await NewInstanceAsync(), await NewInstanceAsync() };

        var readings = await Task.WhenAll(Enumerable.Range(0, 90).Select(n => instances[n % 3].HitAsync("req", "a", TimeSpan.FromMinutes(1), Token).AsTask()));

        Assert.Equal(Enumerable.Range(1, 90).Select(n => (long)n), readings.Select(r => r.Count).Order());
    }

    [Fact]
    public async Task The_Window_Is_The_One_Asked_For_And_The_Counter_Then_Starts_Over()
    {
        var counter = await NewInstanceAsync();

        var first = await counter.HitAsync("req", "a", TimeSpan.FromSeconds(2), Token);
        Assert.InRange(first.RetryAfterSeconds, 1, 2);

        await Task.Delay(TimeSpan.FromMilliseconds(2300), Token);
        Assert.Equal(1, (await counter.HitAsync("req", "a", TimeSpan.FromSeconds(2), Token)).Count);
    }

    [Fact]
    public async Task Redis_Away_Is_Never_Read_As_No_Hits()
    {
        var away = await NewInstanceAsync("127.0.0.1:1");

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(async () => await away.HitAsync("req", "a", TimeSpan.FromMinutes(1), Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(async () => await away.PeekAsync("req", "a", TimeSpan.FromMinutes(1), Token));
    }
}
