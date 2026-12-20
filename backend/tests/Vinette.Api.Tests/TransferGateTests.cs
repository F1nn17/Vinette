using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail;
using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>Admission of imports and exports (VIN-277): one per mailbox, a bounded number per instance, a bounded room for uploads, and everything given back.</summary>
public sealed class TransferGateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static TransferGate Gate(TransferOptions? options = null, IDistributedLock? locks = null) =>
        new(Options.Create(options ?? new TransferOptions { MaxConcurrentTransfers = 2 }), locks ?? new NoDistributedLock());

    [Fact]
    public async Task The_Same_Mailbox_Is_Refused_As_Busy_Until_The_First_Transfer_Ends()
    {
        using var gate = Gate();
        var (first, none) = await gate.EnterAsync("alice@vinette.test", Token);
        var (second, busy) = await gate.EnterAsync("Alice@Vinette.test", Token);

        Assert.NotNull(first);
        Assert.Equal(TransferRefusal.None, none);
        Assert.Null(second);
        Assert.Equal(TransferRefusal.Busy, busy);

        await first.DisposeAsync();
        var (third, again) = await gate.EnterAsync("alice@vinette.test", Token);
        Assert.NotNull(third);
        Assert.Equal(TransferRefusal.None, again);
        await third.DisposeAsync();
    }

    [Fact]
    public async Task An_Instance_Runs_Only_As_Many_Transfers_As_It_May_And_Frees_The_Slot_On_Dispose()
    {
        using var gate = Gate();
        var (a, _) = await gate.EnterAsync("a@vinette.test", Token);
        var (b, _) = await gate.EnterAsync("b@vinette.test", Token);
        var (c, refusal) = await gate.EnterAsync("c@vinette.test", Token);

        Assert.Null(c);
        Assert.Equal(TransferRefusal.Capacity, refusal);
        // The refused one did not keep the mailbox: it can come again as soon as there is room.
        await a!.DisposeAsync();
        var (retry, ok) = await gate.EnterAsync("c@vinette.test", Token);
        Assert.NotNull(retry);
        Assert.Equal(TransferRefusal.None, ok);
        await retry.DisposeAsync();
        await b!.DisposeAsync();
    }

    [Fact]
    public async Task The_Room_For_Uploads_Is_Shared_And_Given_Back_With_The_Lease()
    {
        using var gate = Gate(new TransferOptions { MaxConcurrentTransfers = 3, MaxImportBytes = 4096, MaxSpoolBytes = 10_000 });
        var (a, _) = await gate.EnterAsync("a@vinette.test", Token);
        var (b, _) = await gate.EnterAsync("b@vinette.test", Token);

        Assert.True(a!.TryReserve(6000));
        Assert.False(b!.TryReserve(5000));
        Assert.True(b.TryReserve(4000));
        Assert.Equal(10_000, gate.SpooledBytes);

        await a.DisposeAsync();
        await a.DisposeAsync(); // twice is the same as once
        Assert.Equal(4000, gate.SpooledBytes);
        await b.DisposeAsync();
        Assert.Equal(0, gate.SpooledBytes);
    }

    [Fact]
    public async Task A_Mailbox_Held_By_Another_Instance_Is_Busy_And_Takes_No_Slot_Here()
    {
        using var gate = Gate(new TransferOptions { MaxConcurrentTransfers = 1 }, new TakenElsewhere());

        var (lease, refusal) = await gate.EnterAsync("a@vinette.test", Token);

        Assert.Null(lease);
        Assert.Equal(TransferRefusal.Busy, refusal);
        var (other, _) = await Gate(new TransferOptions { MaxConcurrentTransfers = 1 }).EnterAsync("a@vinette.test", Token);
        Assert.NotNull(other);
        Assert.Equal(0, gate.SpooledBytes);
    }

    [Fact]
    public async Task A_Failure_While_Entering_Gives_Everything_Back()
    {
        using var gate = Gate(new TransferOptions { MaxConcurrentTransfers = 1 }, new Broken());

        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.EnterAsync("a@vinette.test", Token));

        Assert.Equal(0, gate.SpooledBytes);
        using var healthy = Gate(new TransferOptions { MaxConcurrentTransfers = 1 });
        Assert.NotNull((await healthy.EnterAsync("a@vinette.test", Token)).Lease);
    }

    [Fact]
    public void Options_That_Cannot_Work_Are_Refused_At_Start()
    {
        var results = new TransferOptions { MaxImportBytes = 2_000_000, MaxSpoolBytes = 1_000_000, BatchBytes = 100_000 }.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(new object())).ToList();

        Assert.Single(results);
        Assert.Empty(new TransferOptions().Validate(new System.ComponentModel.DataAnnotations.ValidationContext(new object())));
    }

    private sealed class TakenElsewhere : IDistributedLock
    {
        public Task<ILockLease> AcquireAsync(string name, CancellationToken cancellationToken) => throw new SharedStateUnavailableException("taken");
    }

    private sealed class Broken : IDistributedLock
    {
        public Task<ILockLease> AcquireAsync(string name, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");
    }
}
