using Vinette.Core;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>The ceiling on the connections that only check a password (VIN-292): the sign-in is a connection too, and a crowd of them must not open as many as people come.</summary>
public sealed class ShortConnectionGateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_More_Places_Than_The_Limit_Are_Given_And_A_Released_Place_Is_Given_Again()
    {
        using var gate = new ShortConnectionGate(2, TimeSpan.FromMilliseconds(150));
        var first = await gate.EnterAsync(Token);
        var second = await gate.EnterAsync(Token);
        Assert.Equal(2, gate.InUse);

        var busy = await Assert.ThrowsAsync<MailBusyException>(() => gate.EnterAsync(Token));
        Assert.Equal(TimeSpan.FromMilliseconds(150), busy.RetryAfter);
        Assert.Equal(2, gate.InUse);

        first.Dispose();
        first.Dispose(); // a place is given back once, however often it is disposed
        Assert.Equal(1, gate.InUse);
        using var third = await gate.EnterAsync(Token);
        Assert.Equal(2, gate.InUse);
        second.Dispose();
    }

    [Fact]
    public async Task A_Check_That_Waits_Gets_The_Place_When_One_Is_Freed_In_Time()
    {
        using var gate = new ShortConnectionGate(1, TimeSpan.FromSeconds(10));
        var held = await gate.EnterAsync(Token);

        var waiting = gate.EnterAsync(Token);
        Assert.False(waiting.IsCompleted);
        held.Dispose();

        using var place = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(1, gate.InUse);
    }

    [Fact]
    public async Task A_Cancelled_Request_Is_Not_Reported_As_Busy()
    {
        using var gate = new ShortConnectionGate(1, TimeSpan.FromSeconds(10));
        using var held = await gate.EnterAsync(Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = gate.EnterAsync(cancel.Token);

        await cancel.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, gate.InUse);
    }

    [Fact]
    public async Task Many_Checks_At_Once_Never_Hold_More_Places_Than_The_Limit()
    {
        using var gate = new ShortConnectionGate(5, TimeSpan.FromSeconds(30));
        var most = 0;
        var inside = 0;

        await Task.WhenAll(Enumerable.Range(0, 60).Select(async _ =>
        {
            using var place = await gate.EnterAsync(Token);
            var now = Interlocked.Increment(ref inside);
            int seen;
            while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen)
            {
            }

            await Task.Delay(5, Token);
            _ = Interlocked.Decrement(ref inside);
        }));

        Assert.True(most <= 5, $"{most} places were held at once.");
        Assert.Equal(0, gate.InUse);
    }

    [Fact]
    public async Task A_Sign_In_That_Finds_No_Place_Fails_As_Busy_And_Opens_Nothing()
    {
        // The port is closed: had the authenticator connected, the outcome would be ServerUnavailable instead of an exception.
        using var gate = new ShortConnectionGate(1, TimeSpan.FromMilliseconds(100));
        using var held = await gate.EnterAsync(Token);
        var authenticator = new ImapAuthenticator(new ImapConnectionSettings("127.0.0.1", 1, ConnectionSecurity.None, TimeSpan.FromSeconds(5)), gate);

        _ = await Assert.ThrowsAsync<MailBusyException>(() => authenticator.AuthenticateAsync(new LoginRequest("alice@vinette.test", "pass"), new ClientInfo(null, null), Token));
    }

    [Fact]
    public async Task Nonsense_Input_Costs_No_Place()
    {
        using var gate = new ShortConnectionGate(1, TimeSpan.FromMilliseconds(100));
        using var held = await gate.EnterAsync(Token);
        var authenticator = new ImapAuthenticator(new ImapConnectionSettings("127.0.0.1", 1, ConnectionSecurity.None, TimeSpan.FromSeconds(5)), gate);

        var result = await authenticator.AuthenticateAsync(new LoginRequest(string.Empty, "pass"), new ClientInfo(null, null), Token);

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, result.Outcome);
    }

    [Fact]
    public void A_Limit_Below_One_Or_A_Wait_Of_Nothing_Is_Refused()
    {
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => new ShortConnectionGate(0, TimeSpan.FromSeconds(1)));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => new ShortConnectionGate(1, TimeSpan.Zero));
    }
}
