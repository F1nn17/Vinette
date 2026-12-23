using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Scheduling;

namespace Vinette.Api.Tests;

/// <summary>The claims on scheduled messages (ADR-0009): one holder at a time across instances that share the directory, only the holder gives back, a lease that runs out is taken over.</summary>
public sealed class ScheduledMailClaimsTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-claims-test-" + Guid.NewGuid().ToString("N"));
    private readonly Clock clock = new();

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Utc { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => Utc;
    }

    // Two instances: separate objects, the same directory.
    private FileScheduledMailClaims Instance(TimeProvider? time = null, TimeSpan? lease = null) =>
        new(Options.Create(new SchedulingOptions { Path = directory, ClaimLease = lease ?? TimeSpan.FromMinutes(2) }), time ?? clock);

    [Fact]
    public async Task Only_One_Of_Two_Instances_Holds_A_Message()
    {
        var first = Instance();
        var second = Instance();

        await using var held = await first.TryClaimAsync(Id, Token);

        Assert.NotNull(held);
        Assert.Null(await second.TryClaimAsync(Id, Token));
        Assert.True(await second.IsClaimedAsync(Id, Token));
    }

    [Fact]
    public async Task A_Claim_Given_Back_Can_Be_Taken_By_The_Other_Instance()
    {
        var first = Instance();
        var second = Instance();
        var held = await first.TryClaimAsync(Id, Token);

        await held!.DisposeAsync();

        Assert.False(await second.IsClaimedAsync(Id, Token));
        await using var again = await second.TryClaimAsync(Id, Token);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task A_Claim_Whose_Lease_Ran_Out_Is_Taken_Over_And_The_Old_Holder_Cannot_Give_Back_The_New_Claim()
    {
        var first = Instance();
        var second = Instance();
        var old = await first.TryClaimAsync(Id, Token);
        clock.Utc = Now.AddMinutes(3); // the holder stalled for longer than the lease

        await using var taken = await second.TryClaimAsync(Id, Token);
        await old!.DisposeAsync(); // the old holder wakes up and "gives back" what is no longer its own

        Assert.NotNull(taken);
        Assert.True(await first.IsClaimedAsync(Id, Token)); // the new holder's claim is still there
        Assert.Null(await first.TryClaimAsync(Id, Token));
    }

    [Fact]
    public async Task Of_Many_Instances_That_Take_Over_At_Once_Exactly_One_Wins()
    {
        var old = await Instance().TryClaimAsync(Id, Token);
        Assert.NotNull(old);
        clock.Utc = Now.AddMinutes(3);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Instance().TryClaimAsync(Id, Token), Token)));

        Assert.Single(attempts, a => a is not null);
    }

    [Fact]
    public async Task A_Claim_File_That_Is_Being_Written_Counts_As_Held_And_An_Old_Unreadable_One_Does_Not()
    {
        _ = Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Id + ".claim.1");
        await File.WriteAllTextAsync(path, string.Empty, Token); // created, not yet written
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime); // just now, by the clock of the test
        var instance = Instance();

        Assert.True(await instance.IsClaimedAsync(Id, Token));

        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddMinutes(-5)); // its writer died long ago
        Assert.False(await instance.IsClaimedAsync(Id, Token));
        await using var taken = await instance.TryClaimAsync(Id, Token);
        Assert.NotNull(taken);
    }

    /// <summary>Time and timers in the test's hands: nothing runs by itself, and a renewal happens when the test says.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<Action> callbacks = [];

        public DateTimeOffset Utc { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => Utc;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callbacks.Add(() => callback(state));
            return new NoTimer();
        }

        public void Tick() => callbacks.ForEach(c => c());

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_Holder_That_Renews_Every_Third_Of_The_Lease_Is_Held_For_Many_Leases_And_The_Other_Never_Gets_It()
    {
        var time = new ManualTime();
        var lease = TimeSpan.FromMinutes(2);
        var first = Instance(time, lease);
        var second = Instance(time, lease);
        await using var held = await first.TryClaimAsync(Id, Token);

        for (var i = 0; i < 30; i++) // ten leases, by the timer's schedule
        {
            time.Utc += lease / 3;
            time.Tick();
            Assert.True(held!.IsHeld);
            Assert.Null(await second.TryClaimAsync(Id, Token));
        }

        time.Utc += lease + TimeSpan.FromSeconds(1); // and without renewals the claim does run out
        Assert.False(held!.IsHeld);
    }

    [Fact]
    public async Task Looking_At_A_Claim_While_It_Is_Renewed_Never_Shows_It_As_Lost()
    {
        // The renewal replaced the body in place (truncate, then write): a look in between read nothing and the claim was given up for good. Now the body is replaced whole.
        var time = new ManualTime();
        var first = Instance(time);
        await using var held = await first.TryClaimAsync(Id, Token);
        var stop = false;
        var lost = 0;
        var watcher = Task.Run(
            () =>
            {
                while (!Volatile.Read(ref stop))
                {
                    if (!held!.IsHeld)
                    {
                        _ = Interlocked.Increment(ref lost);
                    }
                }
            },
            Token);

        for (var i = 0; i < 20000; i++) // enough renewals that the narrow windows of the rename are met (VIN-348)
        {
            time.Tick(); // the time stands still: the lease cannot run out, only a bad read can lose the claim
        }

        Volatile.Write(ref stop, true);
        await watcher;

        Assert.Equal(0, lost);
        Assert.True(held!.IsHeld);
    }

    [Fact]
    public async Task A_Claim_That_Was_Forgotten_Is_Not_Made_Anew_By_The_Renewal()
    {
        var time = new ManualTime();
        var first = Instance(time);
        await using var held = await first.TryClaimAsync(Id, Token);

        await Instance(time).ForgetAsync(Id, Token); // the message left the queue
        time.Tick();

        Assert.False(held!.IsHeld);
        Assert.Empty(Directory.EnumerateFiles(directory, Id + ".claim.*"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../../etc/passwd")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    public async Task An_Id_That_Is_Not_One_Of_Ours_Never_Reaches_A_Path(string id)
    {
        _ = await Assert.ThrowsAsync<ArgumentException>(() => Instance().TryClaimAsync(id, Token));
    }

    [Fact]
    public async Task The_In_Process_Claims_Follow_The_Same_Rules()
    {
        var claims = new InProcessScheduledMailClaims();
        var first = await claims.TryClaimAsync(Id, Token);

        Assert.NotNull(first);
        Assert.Null(await claims.TryClaimAsync(Id, Token)); // the loser holds nothing, so disposing it (it is null) gives nothing back
        Assert.True(await claims.IsClaimedAsync(Id, Token));
        await first.DisposeAsync();
        await first.DisposeAsync(); // twice is harmless
        Assert.False(await claims.IsClaimedAsync(Id, Token));
    }

    [Fact]
    public async Task A_Claim_Given_Back_Leaves_A_Spent_File_So_The_Numbering_Only_Grows()
    {
        var first = Instance();
        var held = await first.TryClaimAsync(Id, Token);
        await held!.DisposeAsync();

        Assert.Single(Directory.GetFiles(directory, Id + ".claim.*")); // spent, not deleted

        await using var again = await Instance().TryClaimAsync(Id, Token);

        Assert.NotNull(again);
        Assert.Equal([Id + ".claim.2"], Directory.GetFiles(directory, Id + ".claim.*").Select(Path.GetFileName)); // 2, not 1 again
    }

    [Fact]
    public async Task A_Stalled_Holder_That_Gives_Back_Late_Does_Not_Let_A_Third_Instance_In_Beside_The_One_That_Took_Over()
    {
        // The audit's scenario (VNT-11): A stalls past the lease, D takes over (n+1), A gives back, B tries: D is still the holder.
        var a = Instance();
        var d = Instance();
        var b = Instance();
        var stalled = await a.TryClaimAsync(Id, Token);
        clock.Utc = Now + TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1);
        await using var taken = await d.TryClaimAsync(Id, Token);
        Assert.NotNull(taken);

        await stalled!.DisposeAsync();

        Assert.Null(await b.TryClaimAsync(Id, Token));
        Assert.True(taken.IsHeld);
    }

    [Fact]
    public async Task A_Holder_Whose_Lease_Ran_Out_Without_Renewals_Is_No_Longer_Held_Even_If_Nobody_Took_Over()
    {
        var held = await Instance().TryClaimAsync(Id, Token);
        Assert.True(held!.IsHeld);

        clock.Utc = Now + TimeSpan.FromMinutes(3); // the process was stopped: its timer never ran

        Assert.False(held.IsHeld);
        await held.DisposeAsync();
    }

    [Fact]
    public async Task A_Holder_That_Was_Taken_Over_Finds_It_Out_When_It_Asks()
    {
        var stalled = await Instance().TryClaimAsync(Id, Token);
        clock.Utc = Now + TimeSpan.FromMinutes(3);
        await using var taken = await Instance().TryClaimAsync(Id, Token);

        Assert.False(stalled!.IsHeld);
        Assert.True(taken!.IsHeld);
        await stalled.DisposeAsync();
    }

    [Fact]
    public async Task Forgetting_A_Message_Removes_Its_Claims_And_A_Held_One_Then_Writes_Nothing_Back()
    {
        var held = await Instance().TryClaimAsync(Id, Token);

        await Instance().ForgetAsync(Id, Token);
        await held!.DisposeAsync();

        Assert.Empty(Directory.GetFiles(directory, Id + ".claim.*"));
    }

    [Fact]
    public async Task The_Sweep_Removes_Old_Claims_Of_Messages_That_Are_Gone_And_Keeps_The_Others()
    {
        const string Other = "fedcba9876543210fedcba9876543210";
        var instance = Instance();
        await (await instance.TryClaimAsync(Id, Token))!.DisposeAsync();
        await (await instance.TryClaimAsync(Other, Token))!.DisposeAsync();
        File.WriteAllText(Path.Combine(directory, Other + ".json"), "{}"); // this message still exists

        Assert.Equal(0, await instance.SweepOrphansAsync(Token)); // too fresh: its message may be about to be written

        clock.Utc = Now + TimeSpan.FromMinutes(5);
        File.SetLastWriteTimeUtc(Path.Combine(directory, Id + ".claim.1"), Now.UtcDateTime);

        Assert.Equal(1, await instance.SweepOrphansAsync(Token));
        Assert.Empty(Directory.GetFiles(directory, Id + ".claim.*"));
        Assert.Single(Directory.GetFiles(directory, Other + ".claim.*"));
    }
}
