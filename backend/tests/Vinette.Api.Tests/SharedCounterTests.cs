using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>VIN-294: the one counter under the limits of app tokens, in memory. (The Redis counter is run against a real Redis in <see cref="SharedCounterRedisTests"/>.)</summary>
public sealed class SharedCounterTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 12, 0, 5, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Hits_Are_Counted_Per_Name_In_A_Window_And_Start_Over_In_The_Next_One()
    {
        var clock = new Clock(Start);
        var counter = new InMemorySharedCounter(clock);
        var minute = TimeSpan.FromMinutes(1);

        Assert.Equal(1, (await counter.HitAsync("req", "a", minute, Token)).Count);
        Assert.Equal(2, (await counter.HitAsync("req", "a", minute, Token)).Count);
        Assert.Equal(1, (await counter.HitAsync("req", "b", minute, Token)).Count);
        Assert.Equal(1, (await counter.HitAsync("fail", "a", minute, Token)).Count); // another scope is another counter

        clock.Advance(minute);
        Assert.Equal(1, (await counter.HitAsync("req", "a", minute, Token)).Count);
    }

    [Fact]
    public async Task The_Wait_Is_What_Is_Left_Of_The_Window_Of_The_Clock()
    {
        var counter = new InMemorySharedCounter(new Clock(Start)); // five seconds into a minute

        Assert.Equal(55, (await counter.HitAsync("req", "a", TimeSpan.FromMinutes(1), Token)).RetryAfterSeconds);
        Assert.Equal(5, (await counter.HitAsync("req", "a", TimeSpan.FromSeconds(10), Token)).RetryAfterSeconds);
    }

    [Fact]
    public async Task Looking_Does_Not_Count()
    {
        var counter = new InMemorySharedCounter(new Clock(Start));
        var minute = TimeSpan.FromMinutes(1);

        Assert.Equal(0, (await counter.PeekAsync("req", "a", minute, Token)).Count);
        _ = await counter.HitAsync("req", "a", minute, Token);
        Assert.Equal(1, (await counter.PeekAsync("req", "a", minute, Token)).Count);
        Assert.Equal(1, (await counter.PeekAsync("req", "a", minute, Token)).Count);
    }

    [Fact]
    public async Task A_Full_Table_Answers_The_Largest_Count_For_A_New_Name_And_Keeps_The_Others()
    {
        var counter = new InMemorySharedCounter(new Clock(Start));
        var minute = TimeSpan.FromMinutes(1);
        for (var i = 0; i < InMemorySharedCounter.MaxNames; i++)
        {
            _ = await counter.HitAsync("req", "n" + i, minute, Token);
        }

        Assert.Equal(long.MaxValue, (await counter.HitAsync("req", "one-too-many", minute, Token)).Count);
        Assert.Equal(2, (await counter.HitAsync("req", "n0", minute, Token)).Count); // the table was not wiped
    }

    [Fact]
    public async Task The_Limiter_Compares_The_Count_With_The_Maximum_The_Same_Way_In_Both_Stores()
    {
        var limiter = new InMemoryAppTokenLimiter(new Clock(Start));

        Assert.True((await limiter.PeekAsync("req", "a", 2, Token)).Allowed);
        Assert.True((await limiter.HitAsync("req", "a", 2, Token)).Allowed);
        Assert.True((await limiter.HitAsync("req", "a", 2, Token)).Allowed);
        Assert.False((await limiter.HitAsync("req", "a", 2, Token)).Allowed);
        Assert.False((await limiter.PeekAsync("req", "a", 2, Token)).Allowed);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
