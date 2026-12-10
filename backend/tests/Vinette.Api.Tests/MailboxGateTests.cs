using Vinette.Api.Mail;

namespace Vinette.Api.Tests;

/// <summary>One thing at a time per mailbox, and a table that forgets a mailbox as soon as nobody waits for it.</summary>
public sealed class MailboxGateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_Mailbox_Goes_One_At_A_Time_Another_Mailbox_Is_Not_Held_Up()
    {
        var gate = new MailboxGate();
        using var first = await gate.EnterAsync("alice@vinette.test", Token);

        var second = gate.EnterAsync("ALICE@vinette.test", Token); // the same mailbox, however it is spelled
        using var other = await gate.EnterAsync("bob@vinette.test", Token);

        await Task.Delay(50, Token);
        Assert.False(second.IsCompleted);

        first.Dispose();
        using var turn = await second.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.NotNull(turn);
    }

    [Fact]
    public async Task A_Wait_That_Is_Cancelled_Leaves_Nothing_Behind_And_The_Table_Empties()
    {
        var gate = new MailboxGate();
        var held = await gate.EnterAsync("alice@vinette.test", Token);
        using var cancel = new CancellationTokenSource();
        var waiting = gate.EnterAsync("alice@vinette.test", cancel.Token);

        await cancel.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, gate.Busy);

        held.Dispose();
        held.Dispose(); // twice is harmless
        Assert.Equal(0, gate.Busy);
    }
}
