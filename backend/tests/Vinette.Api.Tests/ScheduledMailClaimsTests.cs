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

    [Fact]
    public async Task A_Holder_Keeps_Its_Claim_Alive_By_Renewing_The_Lease()
    {
        // Real time and a short lease: the renewal runs at a third of it, so after several leases the claim is still live.
        var first = Instance(TimeProvider.System, TimeSpan.FromMilliseconds(600));
        var second = Instance(TimeProvider.System, TimeSpan.FromMilliseconds(600));
        await using var held = await first.TryClaimAsync(Id, Token);

        await Task.Delay(TimeSpan.FromMilliseconds(1800), Token);

        Assert.True(held!.IsHeld);
        Assert.Null(await second.TryClaimAsync(Id, Token));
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
}
