using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-286: what every <see cref="INotificationCursors"/> promises about the queue of announcements, in memory and in Redis alike (<see cref="NotificationQueueMemoryTests"/>,
/// <see cref="NotificationQueueRedisTests"/>): queued and moved past in one step, claimed on a lease, retried, given up, and tied to the generation of the webhook.
/// </summary>
public abstract class NotificationQueueContract
{
    protected const string Key = "token-1";

    protected static readonly NotificationCursor Start = new(Stamp: 100, Validity: 7, Uid: 0);

    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>An instance that shares its state with every other one made in the same test (the same Redis, or the same object in memory).</summary>
    protected abstract ValueTask<INotificationCursors> NewInstanceAsync();

    private static QueuedNotification Announcement(uint uid) => new(uid, 0, T0.ToUnixTimeMilliseconds() - 1000, T0.ToUnixTimeMilliseconds());

    private static IReadOnlyList<QueuedNotification> Announcements(params uint[] uids) => [.. uids.Select(Announcement)];

    private static async Task<List<uint>> ClaimUidsAsync(INotificationCursors queue, DateTimeOffset now, int max = 100, long stamp = 100, TimeSpan? lease = null, TimeSpan? maxAge = null) =>
        [.. (await queue.ClaimAsync(Key, stamp, now, lease ?? TimeSpan.FromSeconds(60), maxAge ?? TimeSpan.FromHours(24), max, Token))?.Events.Select(e => e.Uid) ?? []];

    [Fact]
    public async Task Queueing_Moves_The_Position_To_The_Last_Message_And_The_Claim_Is_In_Order_Of_Arrival()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);

        var queued = await queue.EnqueueAsync(Key, Start, Announcements(9, 10, 100, 1000), 50, T0, Token);

        Assert.Equal(4, queued);
        Assert.Equal(Start with { Uid = 1000 }, await queue.GetAsync(Key, Token));
        Assert.Equal<uint[]>([9, 10, 100, 1000], [.. await ClaimUidsAsync(queue, T0)]); // numerically, not as text
    }

    [Fact]
    public async Task Only_The_First_Messages_Of_A_Burst_That_Fit_Are_Queued_And_The_Position_Stops_After_Them()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);

        var queued = await queue.EnqueueAsync(Key, Start, Announcements(1, 2, 3, 4, 5), 3, T0, Token);
        var full = await queue.EnqueueAsync(Key, Start with { Uid = 3 }, Announcements(4, 5), 3, T0, Token);

        Assert.Equal(3, queued);
        Assert.Equal(0, full);
        Assert.Equal(3u, (await queue.GetAsync(Key, Token))!.Value.Uid);
        var first = (await queue.ClaimAsync(Key, 100, T0, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token))!.Events;
        foreach (var announcement in first)
        {
            Assert.True(await queue.CompleteAsync(Key, 100, announcement, Token));
        }

        Assert.Equal(2, await queue.EnqueueAsync(Key, Start with { Uid = 3 }, Announcements(4, 5), 3, T0, Token));
    }

    [Fact]
    public async Task Of_Several_Instances_Queueing_The_Same_Messages_Exactly_One_Wins()
    {
        var instances = new[] { await NewInstanceAsync(), await NewInstanceAsync(), await NewInstanceAsync() };
        await instances[0].StartAsync(Key, Start, Token);

        var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(n => instances[n % 3].EnqueueAsync(Key, Start, Announcements(1, 2), 50, T0, Token).AsTask()));

        Assert.Equal(1, answers.Count(a => a == 2));
        Assert.Equal(29, answers.Count(a => a == -1));
        Assert.Equal<uint[]>([1, 2], [.. await ClaimUidsAsync(instances[1], T0)]);
    }

    [Fact]
    public async Task A_Claimed_Announcement_Is_Held_For_The_Lease_And_Then_Given_Back()
    {
        var queue = await NewInstanceAsync();
        var other = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);
        _ = await queue.EnqueueAsync(Key, Start, Announcements(1), 50, T0, Token);

        Assert.Equal<uint[]>([1], [.. await ClaimUidsAsync(queue, T0)]);
        Assert.Empty(await ClaimUidsAsync(other, T0.AddSeconds(30))); // still leased: the instance that took it may be calling
        Assert.Equal<uint[]>([1], [.. await ClaimUidsAsync(other, T0.AddSeconds(61))]); // that instance died: another takes over
    }

    [Fact]
    public async Task Of_Several_Instances_Claiming_At_Once_Exactly_One_Gets_Each_Announcement()
    {
        var instances = new[] { await NewInstanceAsync(), await NewInstanceAsync(), await NewInstanceAsync() };
        await instances[0].StartAsync(Key, Start, Token);
        _ = await instances[0].EnqueueAsync(Key, Start, Announcements(1, 2, 3, 4, 5, 6), 50, T0, Token);

        var claims = await Task.WhenAll(Enumerable.Range(0, 30).Select(n => ClaimUidsAsync(instances[n % 3], T0, max: 2)));

        var all = claims.SelectMany(c => c).Order().ToList();
        Assert.Equal<uint[]>([1, 2, 3, 4, 5, 6], [.. all]);
    }

    [Fact]
    public async Task A_Failed_Call_Is_Due_Again_Later_With_The_Attempt_Counted()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);
        _ = await queue.EnqueueAsync(Key, Start, Announcements(1), 50, T0, Token);
        var announcement = (await queue.ClaimAsync(Key, 100, T0, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token))!.Events.Single();

        Assert.True(await queue.RetryAsync(Key, 100, announcement, T0.AddMinutes(5), Token));

        Assert.Empty(await ClaimUidsAsync(queue, T0.AddMinutes(4)));
        var again = (await queue.ClaimAsync(Key, 100, T0.AddMinutes(5), TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token))!.Events.Single();
        Assert.Equal(1u, again.Uid);
        Assert.Equal(1, again.Attempt);
        Assert.Equal(announcement.ArrivedMs, again.ArrivedMs);
    }

    [Fact]
    public async Task Giving_Up_Counts_Failures_In_A_Row_And_A_Success_Starts_The_Count_Over()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);
        _ = await queue.EnqueueAsync(Key, Start, Announcements(1, 2, 3, 4), 50, T0, Token);
        var claimed = (await queue.ClaimAsync(Key, 100, T0, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token))!.Events;

        Assert.Equal(1, await queue.GiveUpAsync(Key, 100, claimed[0], Token));
        Assert.Equal(2, await queue.GiveUpAsync(Key, 100, claimed[1], Token));
        Assert.True(await queue.CompleteAsync(Key, 100, claimed[2], Token));
        Assert.Equal(1, await queue.GiveUpAsync(Key, 100, claimed[3], Token));
        Assert.Equal(0, await queue.GiveUpAsync(Key, 100, claimed[3], Token)); // already gone: not counted twice
    }

    [Fact]
    public async Task A_Late_Answer_Does_Not_Bring_Back_An_Announcement_That_Is_Done()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);
        _ = await queue.EnqueueAsync(Key, Start, Announcements(1), 50, T0, Token);
        var announcement = (await queue.ClaimAsync(Key, 100, T0, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token))!.Events.Single();
        Assert.True(await queue.CompleteAsync(Key, 100, announcement, Token));

        Assert.False(await queue.RetryAsync(Key, 100, announcement, T0.AddMinutes(1), Token));
        Assert.False(await queue.CompleteAsync(Key, 100, announcement, Token));

        Assert.Empty(await ClaimUidsAsync(queue, T0.AddHours(1)));
    }

    [Fact]
    public async Task A_Replaced_Or_Removed_Webhook_Leaves_Nothing_For_A_Late_Call_Of_The_Old_One()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);
        _ = await queue.EnqueueAsync(Key, Start, Announcements(1, 2), 50, T0, Token);
        var old = (await queue.ClaimAsync(Key, 100, T0, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token))!.Events;

        await queue.StartAsync(Key, Start with { Stamp = 200, Uid = 2 }, Token); // the user set a new webhook

        Assert.Null(await queue.ClaimAsync(Key, 100, T0.AddHours(1), TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token));
        Assert.False(await queue.RetryAsync(Key, 100, old[0], T0.AddMinutes(1), Token));
        Assert.False(await queue.CompleteAsync(Key, 100, old[0], Token));
        Assert.Equal(0, await queue.GiveUpAsync(Key, 100, old[1], Token));
        Assert.Equal(-1, await queue.EnqueueAsync(Key, Start, Announcements(3), 50, T0, Token));
        Assert.Empty(await ClaimUidsAsync(queue, T0.AddHours(1), stamp: 200)); // nothing of the old one came across

        await queue.ForgetAsync(Key, Token);
        Assert.Null(await queue.GetAsync(Key, Token));
        Assert.Null(await queue.ClaimAsync(Key, 200, T0, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 10, Token));
    }

    [Fact]
    public async Task An_Announcement_That_Waited_Too_Long_Is_Dropped_And_Counted()
    {
        var queue = await NewInstanceAsync();
        await queue.StartAsync(Key, Start, Token);
        _ = await queue.EnqueueAsync(Key, Start, Announcements(1, 2), 50, T0, Token);
        var recent = Announcement(3) with { EnqueuedMs = T0.AddHours(25).ToUnixTimeMilliseconds() };
        _ = await queue.EnqueueAsync(Key, Start with { Uid = 2 }, [recent], 50, T0.AddHours(25), Token);

        var claim = await queue.ClaimAsync(Key, 100, T0.AddHours(25), TimeSpan.FromSeconds(60), TimeSpan.FromHours(24), 10, Token);

        Assert.Equal(2, claim!.Expired);
        Assert.Equal<uint[]>([3], [.. claim.Events.Select(e => e.Uid)]);
    }
}
