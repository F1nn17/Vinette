using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;
using Vinette.Core.Sessions;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>The Redis session store against a real Redis, alone and inside two application instances.</summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class RedisSessionStoreTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Blob = [1, 2, 3, 250, 251];

    private readonly RedisFixture redis;
    private readonly string prefix = $"test-{Guid.NewGuid():N}:";
    private ConnectionMultiplexer connection = null!;
    private RedisSessionStore store = null!;

    public RedisSessionStoreTests(RedisFixture redis) => this.redis = redis;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        store = NewStore(connection, prefix);
    }

    public async ValueTask DisposeAsync() => await connection.DisposeAsync();

    private static RedisSessionStore NewStore(IConnectionMultiplexer multiplexer, string keyPrefix) =>
        new(
            multiplexer,
            Options.Create(new RedisOptions { KeyPrefix = keyPrefix }),
            Options.Create(new SessionLifetimeOptions()),
            new DataProtectionCredentialProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));

    private static Session NewSession(string id, string address = "alice@vinette.test", DateTimeOffset? seen = null) =>
        new(id, address, Blob, Start, seen ?? Start, RememberMe: true, ClientIp: "203.0.113.5");

    [Fact]
    public async Task Extra_Accounts_Are_Kept_In_The_Session_Up_To_The_Limit_Removed_Singly_And_Gone_With_It()
    {
        await store.AddAsync(NewSession("account-session-id"), Token);
        SessionAccount Account(string handle) => new(handle, "work", handle + "@work.example", Blob, Start);

        Assert.Equal(AddAccountResult.Added, await store.AddAccountAsync("account-session-id", Account("a1"), 2, Token));
        Assert.Equal(AddAccountResult.Added, await store.AddAccountAsync("account-session-id", Account("a2"), 2, Token));
        Assert.Equal(AddAccountResult.TooMany, await store.AddAccountAsync("account-session-id", Account("a3"), 2, Token));
        var read = (await store.GetAsync("account-session-id", Token))!;
        Assert.Equal(["a1", "a2"], read.Accounts!.Select(a => a.Handle).Order().ToArray());
        Assert.Equal(Blob, read.Accounts!.First(a => a.Handle == "a1").ProtectedPassword.ToArray());
        Assert.Equal(("work", "a1@work.example"), (read.Accounts!.First(a => a.Handle == "a1").ServerId, read.Accounts!.First(a => a.Handle == "a1").Login));

        Assert.True(await store.RemoveAccountAsync("account-session-id", "a1", Token));
        Assert.False(await store.RemoveAccountAsync("account-session-id", "a1", Token));
        Assert.Equal(["a2"], (await store.GetAsync("account-session-id", Token))!.Accounts!.Select(a => a.Handle).ToArray());

        _ = await store.RemoveAsync("account-session-id", Token);
        Assert.Equal(AddAccountResult.NoSession, await store.AddAccountAsync("account-session-id", Account("a9"), 2, Token));
    }

    [Fact]
    public async Task The_Kind_Of_What_A_Session_Keeps_Is_Stored_And_A_Session_Without_One_Is_A_Password()
    {
        await store.AddAsync(NewSession("sso-session-id") with { Kind = SessionSecretKind.OAuth }, Token);
        await store.AddAsync(NewSession("password-session-id", "bob@vinette.test"), Token);

        Assert.Equal(SessionSecretKind.OAuth, (await store.GetAsync("sso-session-id", Token))!.Kind);
        Assert.Equal(SessionSecretKind.Password, (await store.GetAsync("password-session-id", Token))!.Kind);

        // A session written before the SSO mode existed has no such field: it must still be read, as a password.
        var key = (RedisKey)$"{prefix}session:{RedisSessionStore.Digest("password-session-id")}";
        await connection.GetDatabase().HashDeleteAsync(key, "kind");
        Assert.Equal(SessionSecretKind.Password, (await store.GetAsync("password-session-id", Token))!.Kind);
    }

    [Theory]
    [InlineData("created", "not-a-number")]
    [InlineData("seen", "99999999999999999999999")]
    [InlineData("created", "9223372036854775807")]
    public async Task A_Damaged_Field_Makes_The_Session_Absent_And_Not_A_Server_Error(string field, string value)
    {
        await store.AddAsync(NewSession("damaged-session-id"), Token);
        var key = (RedisKey)$"{prefix}session:{RedisSessionStore.Digest("damaged-session-id")}";
        await connection.GetDatabase().HashSetAsync(key, field, value);

        Assert.Null(await store.GetAsync("damaged-session-id", Token));
    }

    [Fact]
    public async Task New_Tokens_Replace_The_Secret_Of_A_Session_That_Exists_And_Create_Nothing_Otherwise()
    {
        await store.AddAsync(NewSession("replaced-session-id") with { Kind = SessionSecretKind.OAuth }, Token);

        var replaced = await store.ReplaceSecretAsync("replaced-session-id", new byte[] { 9, 8, 7 }, Token);
        var absent = await store.ReplaceSecretAsync("never-existed-session-id", new byte[] { 9 }, Token);

        Assert.True(replaced);
        Assert.False(absent);
        Assert.Equal(new byte[] { 9, 8, 7 }, (await store.GetAsync("replaced-session-id", Token))!.ProtectedPassword.ToArray());
        Assert.Null(await store.GetAsync("never-existed-session-id", Token));
        Assert.Equal(SessionSecretKind.OAuth, (await store.GetAsync("replaced-session-id", Token))!.Kind);
    }

    [Fact]
    public async Task A_Stored_Session_Is_Read_Back_Unchanged()
    {
        await store.AddAsync(NewSession("s1"), Token);

        var session = await store.GetAsync("s1", Token);

        Assert.NotNull(session);
        Assert.Equal("alice@vinette.test", session.Address);
        Assert.Equal(Blob, session.ProtectedPassword.ToArray());
        Assert.Equal(Start, session.CreatedAt);
        Assert.Equal(Start, session.LastSeenAt);
        Assert.True(session.RememberMe);
        Assert.Equal("203.0.113.5", session.ClientIp);
    }

    [Fact]
    public async Task A_Session_Without_A_Client_Address_Is_Stored()
    {
        await store.AddAsync(NewSession("s1") with { ClientIp = null, RememberMe = false }, Token);

        var session = await store.GetAsync("s1", Token);

        Assert.NotNull(session);
        Assert.Null(session.ClientIp);
        Assert.False(session.RememberMe);
    }

    [Fact]
    public async Task An_Unknown_Session_Is_Not_Found()
    {
        Assert.Null(await store.GetAsync("nope", Token));
        Assert.False(await store.TouchAsync("nope", Start, Token));
        Assert.False(await store.RemoveAsync("nope", Token));
    }

    [Fact]
    public async Task Adding_The_Same_Id_Twice_Fails_And_Keeps_The_First()
    {
        await store.AddAsync(NewSession("s1"), Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AddAsync(NewSession("s1", "bob@vinette.test"), Token));

        Assert.Equal("alice@vinette.test", (await store.GetAsync("s1", Token))!.Address);
    }

    [Fact]
    public async Task Touch_Moves_The_Last_Seen_Time_Forward_Only()
    {
        await store.AddAsync(NewSession("s1"), Token);

        Assert.True(await store.TouchAsync("s1", Start.AddMinutes(10), Token));
        Assert.True(await store.TouchAsync("s1", Start.AddMinutes(5), Token)); // late request: exists, but no step back

        Assert.Equal(Start.AddMinutes(10), (await store.GetAsync("s1", Token))!.LastSeenAt);
    }

    [Fact]
    public async Task Remove_Deletes_The_Session()
    {
        await store.AddAsync(NewSession("s1"), Token);

        Assert.True(await store.RemoveAsync("s1", Token));

        Assert.Null(await store.GetAsync("s1", Token));
        Assert.False(await store.RemoveAsync("s1", Token));
    }

    [Fact]
    public async Task Sessions_Of_One_Mailbox_Are_Signed_Out_Together_Without_Touching_Others()
    {
        await store.AddAsync(NewSession("a1"), Token);
        await store.AddAsync(NewSession("a2", "ALICE@vinette.test"), Token); // the same mailbox, other letter case
        await store.AddAsync(NewSession("b1", "bob@vinette.test"), Token);

        var removed = await store.RemoveAllForAddressAsync("alice@vinette.test", Token);

        Assert.Equal(2, removed);
        Assert.Null(await store.GetAsync("a1", Token));
        Assert.Null(await store.GetAsync("a2", Token));
        Assert.NotNull(await store.GetAsync("b1", Token));
    }

    [Fact]
    public async Task Remove_Where_Removes_Only_What_The_Predicate_Selects()
    {
        await store.AddAsync(NewSession("old", seen: Start.AddHours(-5)), Token);
        await store.AddAsync(NewSession("fresh", "bob@vinette.test", seen: Start), Token);

        var removed = await store.RemoveWhereAsync(s => s.LastSeenAt < Start.AddHours(-1), Token);

        Assert.Equal(1, removed);
        Assert.Null(await store.GetAsync("old", Token));
        Assert.NotNull(await store.GetAsync("fresh", Token));
    }

    [Fact]
    public async Task Remove_Where_Ignores_Keys_Of_Other_Prefixes()
    {
        var other = NewStore(connection, $"other-{Guid.NewGuid():N}:");
        await other.AddAsync(NewSession("foreign"), Token);
        await store.AddAsync(NewSession("mine"), Token);

        var removed = await store.RemoveWhereAsync(_ => true, Token);

        Assert.Equal(1, removed);
        Assert.NotNull(await other.GetAsync("foreign", Token));
    }

    [Fact]
    public async Task Many_Sessions_Added_At_Once_Are_All_Stored_And_None_Is_Reported_As_A_Duplicate()
    {
        // Under load a transaction may be aborted without any key existing (a slow check, a busy connection): that must not be
        // reported as "already exists", and a session that is new must always get stored.
        var ids = Enumerable.Range(0, 200).Select(i => $"burst-{i}").ToList();

        await Task.WhenAll(ids.Select(id => store.AddAsync(NewSession(id, $"user{id}@vinette.test"), Token)));

        foreach (var id in ids)
        {
            Assert.NotNull(await store.GetAsync(id, Token));
        }
    }

    [Fact]
    public async Task Adding_A_Session_Whose_Id_Exists_Is_Still_Refused()
    {
        await store.AddAsync(NewSession("twice"), Token);

        var again = await Record.ExceptionAsync(() => store.AddAsync(NewSession("twice", "bob@vinette.test"), Token));

        Assert.IsType<InvalidOperationException>(again);
        Assert.Equal("alice@vinette.test", (await store.GetAsync("twice", Token))!.Address); // the first one is untouched
    }

    [Fact]
    public async Task Redis_Holds_The_Session_Id_Nowhere_And_The_Address_In_No_Key_Name_But_The_Store_Still_Finds_Them()
    {
        const string id = "the-cookie-value-a1b2c3d4";
        await store.AddAsync(NewSession(id), Token);
        var database = connection.GetDatabase();

        var seen = new List<string>();
        var names = new List<string>();
        foreach (var server in connection.GetServers())
        {
            await foreach (var key in server.KeysAsync(pattern: prefix + "*"))
            {
                seen.Add(key.ToString());
                names.Add(key.ToString());
                var type = await database.KeyTypeAsync(key);
                if (type == RedisType.Hash)
                {
                    seen.AddRange((await database.HashGetAllAsync(key)).Select(e => e.Name.ToString() + "=" + System.Text.Encoding.Latin1.GetString((byte[])e.Value!)));
                }
                else if (type == RedisType.Set)
                {
                    seen.AddRange((await database.SetMembersAsync(key)).Select(m => m.ToString()));
                }
            }
        }

        Assert.NotEmpty(seen);
        Assert.DoesNotContain(seen, text => text.Contains(id, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, text => text.Contains("alice@vinette.test", StringComparison.OrdinalIgnoreCase)); // the address is in the record itself, which the store needs
        Assert.Equal(id, (await store.ListForAddressAsync("alice@vinette.test", Token)).Single().Id); // the id is given back where it is needed
        Assert.True(await store.RemoveAsync(id, Token));
        Assert.Empty(await store.ListForAddressAsync("alice@vinette.test", Token));
    }

    [Fact]
    public async Task Sessions_Expire_In_Redis_On_Their_Own()
    {
        await store.AddAsync(NewSession("s1"), Token);

        var ttl = await connection.GetDatabase().KeyTimeToLiveAsync($"{prefix}session:{RedisSessionStore.Digest("s1")}");

        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value, TimeSpan.FromDays(30), TimeSpan.FromDays(31));
    }

    [Fact]
    public async Task A_Session_Created_By_One_Instance_Is_Valid_On_Another()
    {
        const string settingStore = "Session:Store";
        void Configure(IWebHostBuilder b)
        {
            b.UseSetting(settingStore, "Redis");
            b.UseSetting("Redis:ConnectionString", redis.ConnectionString);
            b.UseSetting("Redis:KeyPrefix", prefix);
        }

        using var first = new WebApplicationFactory<Program>().WithWebHostBuilder(Configure);
        using var second = new WebApplicationFactory<Program>().WithWebHostBuilder(Configure);
        Assert.IsType<RedisSessionStore>(first.Services.GetRequiredService<ISessionStore>());

        var created = await first.Services.GetRequiredService<SessionService>().CreateAsync("alice@vinette.test", "s3cret", false, "203.0.113.5", Token);

        Assert.NotNull(created);
        var onSecond = second.Services.GetRequiredService<SessionService>();
        var seen = await onSecond.GetValidAsync(created.Id, Token);
        Assert.NotNull(seen);
        Assert.Equal("alice@vinette.test", seen.Address);
    }
}
