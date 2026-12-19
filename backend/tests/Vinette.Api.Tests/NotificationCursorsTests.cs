using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>The positions of notifications (VIN-255) in process memory: the rules every store keeps.</summary>
public sealed class NotificationCursorsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly NotificationCursor Start = new(Stamp: 100, Validity: 7, Uid: 10);

    [Fact]
    public async Task Nothing_Is_Kept_Before_The_Start()
    {
        var cursors = new InMemoryNotificationCursors();

        Assert.Null(await cursors.GetAsync("a", Token));
    }

    [Fact]
    public async Task Only_One_Of_Two_Callers_Moves_The_Position_Past_A_Message()
    {
        var cursors = new InMemoryNotificationCursors();
        await cursors.StartAsync("a", Start, Token);

        var first = await cursors.AdvanceAsync("a", Start, 11, Token);
        var second = await cursors.AdvanceAsync("a", Start, 11, Token);

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(Start with { Uid = 11 }, await cursors.GetAsync("a", Token));
    }

    [Fact]
    public async Task Starting_Again_Keeps_The_Position_Of_The_Same_Webhook_And_Numbering()
    {
        var cursors = new InMemoryNotificationCursors();
        await cursors.StartAsync("a", Start, Token);
        _ = await cursors.AdvanceAsync("a", Start, 12, Token);

        await cursors.StartAsync("a", Start with { Uid = 50 }, Token);

        Assert.Equal(12u, (await cursors.GetAsync("a", Token))!.Value.Uid);
    }

    [Fact]
    public async Task A_New_Webhook_Or_New_Numbering_Starts_Afresh()
    {
        var cursors = new InMemoryNotificationCursors();
        await cursors.StartAsync("a", Start, Token);

        await cursors.StartAsync("a", Start with { Stamp = 200, Uid = 3 }, Token);
        Assert.Equal(new NotificationCursor(200, 7, 3), await cursors.GetAsync("a", Token));

        await cursors.StartAsync("a", new NotificationCursor(200, 8, 1), Token);
        Assert.Equal(new NotificationCursor(200, 8, 1), await cursors.GetAsync("a", Token));
    }

    [Fact]
    public async Task A_Forgotten_Position_Cannot_Be_Moved()
    {
        var cursors = new InMemoryNotificationCursors();
        await cursors.StartAsync("a", Start, Token);

        await cursors.ForgetAsync("a", Token);

        Assert.Null(await cursors.GetAsync("a", Token));
        Assert.False(await cursors.AdvanceAsync("a", Start, 11, Token));
    }

    [Fact]
    public async Task Notifications_Are_Kept_Apart()
    {
        var cursors = new InMemoryNotificationCursors();
        await cursors.StartAsync("a", Start, Token);
        await cursors.StartAsync("b", Start with { Uid = 99 }, Token);

        _ = await cursors.AdvanceAsync("a", Start, 11, Token);

        Assert.Equal(99u, (await cursors.GetAsync("b", Token))!.Value.Uid);
    }
}
