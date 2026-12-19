using Vinette.Api.Sessions;
using Vinette.Core.Sessions;

namespace Vinette.Api.Tests;

/// <summary>The extra accounts kept inside a session (VIN-247): added up to the limit in one step, removed one by one, and gone with the session.</summary>
public sealed class AccountSessionStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Session NewSession(string id) => new(id, "alice@vinette.test", new byte[] { 1 }, Start, Start, false, null);

    private static SessionAccount Account(string handle) => new(handle, "work", handle + "@work.example", new byte[] { 9, 9 }, Start);

    [Fact]
    public async Task Accounts_Are_Added_Up_To_The_Limit_And_Not_Beyond()
    {
        var store = new InMemorySessionStore();
        await store.AddAsync(NewSession("s1"), Token);

        Assert.Equal(AddAccountResult.Added, await store.AddAccountAsync("s1", Account("a1"), 2, Token));
        Assert.Equal(AddAccountResult.Added, await store.AddAccountAsync("s1", Account("a2"), 2, Token));
        Assert.Equal(AddAccountResult.TooMany, await store.AddAccountAsync("s1", Account("a3"), 2, Token));

        Assert.Equal(["a1", "a2"], (await store.GetAsync("s1", Token))!.Accounts!.Select(a => a.Handle).ToArray());
    }

    [Fact]
    public async Task Connects_That_Arrive_Together_Cannot_Pass_The_Limit()
    {
        var store = new InMemorySessionStore();
        await store.AddAsync(NewSession("s1"), Token);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => store.AddAccountAsync("s1", Account("a" + i), 3, Token)));

        Assert.Equal(3, results.Count(r => r == AddAccountResult.Added));
        Assert.Equal(3, (await store.GetAsync("s1", Token))!.Accounts!.Count);
    }

    [Fact]
    public async Task An_Account_Is_Only_Of_The_Session_It_Was_Added_To()
    {
        var store = new InMemorySessionStore();
        await store.AddAsync(NewSession("s1"), Token);
        await store.AddAsync(NewSession("s2"), Token);
        _ = await store.AddAccountAsync("s1", Account("a1"), 3, Token);

        Assert.Empty((await store.GetAsync("s2", Token))!.Accounts ?? []);
        Assert.False(await store.RemoveAccountAsync("s2", "a1", Token));
        Assert.True(await store.RemoveAccountAsync("s1", "a1", Token));
        Assert.False(await store.RemoveAccountAsync("s1", "a1", Token));
        Assert.Equal(AddAccountResult.NoSession, await store.AddAccountAsync("missing", Account("a1"), 3, Token));
    }

    [Fact]
    public async Task The_Accounts_Go_When_The_Session_Does()
    {
        var store = new InMemorySessionStore();
        await store.AddAsync(NewSession("s1"), Token);
        _ = await store.AddAccountAsync("s1", Account("a1"), 3, Token);

        _ = await store.RemoveAsync("s1", Token);

        Assert.Null(await store.GetAsync("s1", Token));
        Assert.Equal(AddAccountResult.NoSession, await store.AddAccountAsync("s1", Account("a2"), 3, Token));
    }

    [Fact]
    public void The_Text_Of_An_Account_Hides_The_Password()
    {
        Assert.DoesNotContain("9", Account("a1").ToString().Replace("a1", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("***", Account("a1").ToString(), StringComparison.Ordinal);
    }
}
