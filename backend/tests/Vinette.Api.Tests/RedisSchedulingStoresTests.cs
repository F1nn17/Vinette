using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Oidc;
using Vinette.Api.Scheduling;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Scheduling;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-285 (ADR-0032), against a real Redis and two independent "instances" (each with its own connection and its own store objects, sharing nothing but Redis and the key ring): the queue of
/// scheduled messages and the refresh chains kept as versioned documents. Of two writers that read the same revision exactly one wins and a message that was removed stays removed whatever
/// the pause of the writer; the claim of a message has one holder, ends by itself and is lost by a holder that stalled; the mail is encrypted at rest; Redis away is an error and not an empty queue;
/// and the files move into Redis and back without leaving a copy.
/// </summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class RedisSchedulingStoresTests(RedisFixture redis) : IAsyncLifetime
{
    private const string Alice = "alice@vinette.test";

    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static readonly byte[] Mail = Encoding.UTF8.GetBytes("Subject: secret subject\r\n\r\nsecret body");

    private readonly string prefix = $"sched-{Guid.NewGuid():N}:";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-sched-redis-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<ConnectionMultiplexer> connections = [];
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private RedisOptions RedisOptions => new() { KeyPrefix = prefix };

    private async Task<ConnectionMultiplexer> ConnectAsync()
    {
        var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        connections.Add(connection);
        return connection;
    }

    private async Task<RedisScheduledMailStore> NewStoreAsync()
    {
        var connection = await ConnectAsync();
        return new RedisScheduledMailStore(new RedisCasDocuments(connection, Options.Create(RedisOptions)), connection, Options.Create(RedisOptions), Options.Create(new SchedulingOptions()), protection);
    }

    private async Task<RedisScheduledMailClaims> NewClaimsAsync(TimeSpan? lease = null, TimeProvider? time = null) =>
        new(await ConnectAsync(), Options.Create(RedisOptions), Options.Create(new SchedulingOptions { ClaimLease = lease ?? TimeSpan.FromSeconds(30) }), time ?? TimeProvider.System);

    private async Task<RedisRefreshChains> NewChainsAsync(DateTimeOffset? now = null, RefreshTurns? turns = null)
    {
        var connection = await ConnectAsync();
        return new RedisRefreshChains(new RedisCasDocuments(connection, Options.Create(RedisOptions)), protection, new FixedTime(now ?? Now), turns);
    }

    private static ScheduledMail Item(string mailbox = Alice, DateTimeOffset? at = null, ScheduledState state = ScheduledState.Pending) => new(
        Guid.NewGuid().ToString("N"),
        mailbox,
        at ?? Now.AddHours(1),
        Now,
        "Привет",
        [new MailAddressInfo("Анна", "anna@example.org")],
        [],
        [new MailAddressInfo("", "hidden@example.org")],
        "m@vinette.test",
        state,
        ProtectedPassword: "CfDJ8-secret");

    /// <summary>Instance A reads the description and waits; instance B does its work and finishes; then A goes on with what it read.</summary>
    private static async Task StaleAsync(Action<Func<Task>?> setPause, Func<Task> meanwhile, Func<Task> staleChange, TimeSpan? pause = null)
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setPause(async () =>
        {
            read.TrySetResult();
            await go.Task;
        });
        var stale = Task.Run(staleChange, Token);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        setPause(null);
        await meanwhile();
        if (pause is { } wait)
        {
            await Task.Delay(wait, Token); // longer than any lease: nothing depends on how long a step takes
        }

        go.SetResult();
        await stale;
    }

    // ---- the queue ---------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Message_Added_By_One_Instance_Is_Found_Whole_By_Another_And_Its_Mail_Is_Encrypted_At_Rest()
    {
        var a = await NewStoreAsync();
        var b = await NewStoreAsync();
        var item = Item();
        await a.AddAsync(item, Mail, Token);

        var found = Assert.Single(await b.ListAsync("ALICE@vinette.test", Token));
        Assert.Equal((item.Id, item.Mailbox, item.Subject, item.ProtectedPassword, 0), (found.Id, found.Mailbox, found.Subject, found.ProtectedPassword, found.Revision));
        Assert.Equal(item.Bcc, found.Bcc);
        Assert.Equal(Mail, await b.ReadRawAsync(item.Id, Token));
        Assert.Empty(await b.ListAsync("bob@vinette.test", Token));
        Assert.Null(await b.GetAsync("bob@vinette.test", item.Id, Token));

        var stored = (byte[]?)await (await ConnectAsync()).GetDatabase().StringGetAsync(prefix + "scheduled:raw:" + item.Id);
        Assert.NotNull(stored);
        Assert.DoesNotContain("secret body", Encoding.UTF8.GetString(stored));
        Assert.NotNull((await (await ConnectAsync()).GetDatabase().KeyTimeToLiveAsync(prefix + "scheduled:raw:" + item.Id))); // it ends by itself if a crash leaves it behind
    }

    [Fact]
    public async Task What_Is_Due_And_What_Is_Taken_Is_Told_Across_Instances()
    {
        var a = await NewStoreAsync();
        var b = await NewStoreAsync();
        var soon = Item(at: Now.AddMinutes(1));
        var late = Item(at: Now.AddDays(1));
        var sending = Item(state: ScheduledState.Sending);
        foreach (var item in new[] { soon, late, sending })
        {
            await a.AddAsync(item, Mail, Token);
        }

        Assert.Equal([soon.Id], (await b.DueAsync(Now.AddHours(2), Token)).Select(m => m.Id));
        Assert.Equal([sending.Id], (await b.ClaimedAsync(Token)).Select(m => m.Id));
    }

    [Fact]
    public async Task Of_Two_Instances_That_Read_The_Same_Revision_Exactly_One_Writes()
    {
        var a = await NewStoreAsync();
        var b = await NewStoreAsync();
        var item = Item();
        await a.AddAsync(item, Mail, Token);
        var read = (await a.GetAsync(Alice, item.Id, Token))!;

        var first = await a.TryWriteAsync(read with { Attempts = 1 }, ScheduledState.Pending, Token);
        var second = await b.TryWriteAsync(read with { Attempts = 2 }, ScheduledState.Pending, Token);

        Assert.NotNull(first);
        Assert.Equal(1, first.Revision);
        Assert.Null(second);
        Assert.Equal(1, (await b.GetAsync(Alice, item.Id, Token))!.Attempts);
    }

    [Fact]
    public async Task A_Taker_That_Paused_Longer_Than_Any_Lease_Cannot_Bring_Back_A_Message_That_Was_Removed()
    {
        var a = await NewStoreAsync();
        var b = await NewStoreAsync();
        var item = Item();
        await a.AddAsync(item, Mail, Token);
        var read = (await a.GetAsync(Alice, item.Id, Token))!;
        ScheduledMail? written = read;

        await StaleAsync(p => a.AfterRead = p, () => b.RemoveAsync(Alice, item.Id, Token), async () => written = await a.TryWriteAsync(read with { State = ScheduledState.Sending }, ScheduledState.Pending, Token), TimeSpan.FromSeconds(2));

        Assert.Null(written);
        Assert.Null(await b.GetAsync(Alice, item.Id, Token));
        Assert.Empty(await a.ListAsync(Alice, Token));
        Assert.Null(await a.ReadRawAsync(item.Id, Token));
        Assert.False(await a.UpdateAsync(read, Token)); // the unguarded update does not bring it back either
    }

    [Fact]
    public async Task Of_Two_Takers_Of_The_Same_Message_In_The_Same_State_Exactly_One_Wins()
    {
        var a = await NewStoreAsync();
        var b = await NewStoreAsync();
        var item = Item();
        await a.AddAsync(item, Mail, Token);

        var results = await Task.WhenAll(
            Task.Run(() => a.UpdateIfStateAsync(item with { State = ScheduledState.Sending }, ScheduledState.Pending, Token), Token),
            Task.Run(() => b.UpdateIfStateAsync(item with { State = ScheduledState.Cancelling }, ScheduledState.Pending, Token), Token));

        Assert.Single(results, won => won);
        Assert.Contains((await a.GetAsync(Alice, item.Id, Token))!.State, new[] { ScheduledState.Sending, ScheduledState.Cancelling });
    }

    [Fact]
    public async Task Removing_Takes_The_Description_The_Mail_And_The_Password_Of_Only_The_Owner_And_Dropping_The_Mail_Keeps_The_Note()
    {
        var a = await NewStoreAsync();
        var kept = Item();
        var gone = Item();
        await a.AddAsync(kept, Mail, Token);
        await a.AddAsync(gone, Mail, Token);

        Assert.False(await a.RemoveAsync("bob@vinette.test", gone.Id, Token));
        Assert.True(await a.RemoveAsync("ALICE@vinette.test", gone.Id, Token));
        Assert.False(await a.RemoveAsync(Alice, gone.Id, Token));
        await a.DropRawAsync(kept.Id, Token);

        Assert.Equal([kept.Id], (await a.ListAsync(Alice, Token)).Select(m => m.Id));
        Assert.Null(await a.ReadRawAsync(gone.Id, Token));
        Assert.Null(await a.ReadRawAsync(kept.Id, Token));
        Assert.Equal("CfDJ8-secret", (await a.GetAsync(Alice, kept.Id, Token))!.ProtectedPassword);
        Assert.Empty(await (await NewStoreAsync()).ListAsync("bob@vinette.test", Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789")]
    public async Task An_Id_That_Is_Not_32_Lower_Case_Hex_Digits_Is_Not_A_Message(string id)
    {
        var a = await NewStoreAsync();

        Assert.Null(await a.GetAsync(Alice, id, Token));
        Assert.Null(await a.ReadRawAsync(id, Token));
        Assert.False(await a.RemoveAsync(Alice, id, Token));
        _ = await Assert.ThrowsAsync<ArgumentException>(() => a.AddAsync(Item() with { Id = id }, Mail, Token));
    }

    [Fact]
    public async Task Redis_Away_Is_An_Error_And_Not_An_Empty_Queue()
    {
        var configuration = ConfigurationOptions.Parse("127.0.0.1:1");
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 300;
        configuration.SyncTimeout = 300;
        configuration.AsyncTimeout = 300;
        var away = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(away);
        var store = new RedisScheduledMailStore(new RedisCasDocuments(away, Options.Create(RedisOptions)), away, Options.Create(RedisOptions), Options.Create(new SchedulingOptions()), protection);
        var claims = new RedisScheduledMailClaims(away, Options.Create(RedisOptions), Options.Create(new SchedulingOptions()), TimeProvider.System);
        var chains = new RedisRefreshChains(new RedisCasDocuments(away, Options.Create(RedisOptions)), protection, TimeProvider.System);

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => store.ListAsync(Alice, Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => store.DueAsync(Now, Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => store.AddAsync(Item(), Mail, Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => claims.TryClaimAsync(Guid.NewGuid().ToString("N"), Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => chains.ReadAsync(Guid.NewGuid().ToString("N"), Token));
    }

    [Fact]
    public async Task The_Shell_Of_A_Removed_Message_Keeps_Its_Version_For_A_While_And_Then_Goes_And_A_Stale_Writer_Is_Refused_Both_Times()
    {
        var connection = await ConnectAsync();
        var documents = new RedisCasDocuments(connection, Options.Create(RedisOptions));
        var id = Guid.NewGuid().ToString("N");

        Assert.True(await documents.TryWriteAsync("x", id, RedisCasDocuments.None, [1], Token));
        Assert.True(await documents.TryWriteAsync("x", id, 1, [], Token, TimeSpan.FromSeconds(1)));
        Assert.False(await documents.TryWriteAsync("x", id, 1, [2], Token)); // the shell holds the version
        Assert.NotNull(await connection.GetDatabase().KeyTimeToLiveAsync(prefix + "doc:x:" + id));

        await Task.Delay(TimeSpan.FromSeconds(1.5), Token);

        Assert.False(await documents.TryWriteAsync("x", id, 1, [2], Token)); // a writer from before the removal is refused: the version is 0 now
        Assert.Empty(await documents.IdsAsync("x", Token));
        Assert.True(await documents.TryWriteAsync("x", id, RedisCasDocuments.None, [3], Token)); // only a writer that means to create it is let in
        Assert.Null(await connection.GetDatabase().KeyTimeToLiveAsync(prefix + "doc:x:" + id));
    }

    // ---- the claims --------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Message_Has_One_Holder_At_A_Time_And_Only_The_Holder_Gives_It_Back()
    {
        var a = await NewClaimsAsync();
        var b = await NewClaimsAsync();
        var id = Guid.NewGuid().ToString("N");

        await using (var mine = await a.TryClaimAsync(id, Token))
        {
            Assert.NotNull(mine);
            Assert.True(mine.IsHeld);
            Assert.Null(await b.TryClaimAsync(id, Token));
            Assert.True(await b.IsClaimedAsync(id, Token));
        }

        Assert.False(await b.IsClaimedAsync(id, Token));
        await using var theirs = await b.TryClaimAsync(id, Token);
        Assert.NotNull(theirs);
        Assert.True(theirs.IsHeld);
    }

    [Fact]
    public async Task A_Claim_Ends_By_Itself_And_A_Holder_That_Stalled_Past_It_Finds_It_Is_Not_The_Holder_Any_More()
    {
        var a = await NewClaimsAsync(TimeSpan.FromSeconds(1), new StalledTime()); // a holder whose timer never runs: a process that was stopped, it does not renew
        var b = await NewClaimsAsync(TimeSpan.FromSeconds(30));
        var id = Guid.NewGuid().ToString("N");

        await using var stalled = await a.TryClaimAsync(id, Token);
        Assert.NotNull(stalled);
        Assert.True(stalled.IsHeld);
        Assert.Null(await b.TryClaimAsync(id, Token));
        await Task.Delay(TimeSpan.FromSeconds(1.5), Token);

        await using var successor = await b.TryClaimAsync(id, Token);
        Assert.NotNull(successor);
        Assert.True(successor.IsHeld);
        Assert.False(stalled.IsHeld); // the old holder asks Redis, not a flag: it is not the holder
        await stalled.DisposeAsync();
        Assert.True(successor.IsHeld); // and what it gives back is not the successor's claim
    }

    [Fact]
    public async Task A_Claim_That_Is_Renewed_Stays_Held_Past_Its_Lease_And_Forgetting_Frees_A_Message_That_Has_Left_The_Queue()
    {
        var a = await NewClaimsAsync(TimeSpan.FromSeconds(1));
        var b = await NewClaimsAsync(TimeSpan.FromSeconds(30));
        var id = Guid.NewGuid().ToString("N");

        await using var held = await a.TryClaimAsync(id, Token);
        Assert.NotNull(held);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Token); // renewed at a third of the lease
        Assert.True(held.IsHeld);
        Assert.Null(await b.TryClaimAsync(id, Token));

        await b.ForgetAsync(id, Token);
        Assert.False(held.IsHeld);
        Assert.Equal(0, await b.SweepOrphansAsync(Token));
    }

    // ---- the refresh chains ------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Chain_Made_By_One_Instance_Is_Read_And_Replaced_By_Another_And_Is_Encrypted_At_Rest()
    {
        var a = await NewChainsAsync();
        var b = await NewChainsAsync();
        var id = await a.CreateAsync(new RefreshGrant("refresh-1", Now.AddHours(8)), Token);

        Assert.Equal("refresh-1", (await b.ReadAsync(id, Token))!.RefreshToken);
        Assert.True(await b.WriteAsync(id, new RefreshGrant("refresh-2", Now.AddHours(8)), Token));
        Assert.Equal("refresh-2", (await a.ReadAsync(id, Token))!.RefreshToken);

        var stored = (byte[]?)await (await ConnectAsync()).GetDatabase().HashGetAsync(prefix + "doc:" + RedisRefreshChains.Kind + ":" + id, "d");
        Assert.NotNull(stored);
        Assert.DoesNotContain("refresh-2", Encoding.UTF8.GetString(stored));
    }

    [Fact]
    public async Task A_Chain_That_Was_Removed_Is_Not_Brought_Back_By_A_Refresh_That_Was_Under_Way()
    {
        var a = await NewChainsAsync();
        var b = await NewChainsAsync();
        var id = await a.CreateAsync(new RefreshGrant("refresh-1", Now.AddHours(8)), Token);

        Assert.True(await a.WriteAsync(id, new RefreshGrant("refresh-2", Now.AddHours(8)), Token));
        await b.DeleteAsync(id, Token);
        Assert.False(await a.WriteAsync(id, new RefreshGrant("refresh-3", Now.AddHours(8)), Token)); // refused, as with the files (ADR-0017)

        Assert.Null(await a.ReadAsync(id, Token));
        Assert.Null(await b.ReadAsync(id, Token));
    }

    [Fact]
    public async Task A_Chain_That_Ran_Out_Is_Of_No_Use_And_The_Sweep_Empties_It_Under_Its_Turn_And_Keeps_The_Others()
    {
        var connection = await ConnectAsync();
        var documents = new RedisCasDocuments(connection, Options.Create(RedisOptions));
        var locks = new RedisDistributedLock(connection, Options.Create(RedisOptions), Options.Create(new SharedStateOptions { Store = SharedStoreKind.Redis }), TimeProvider.System);
        var turns = new RefreshTurns(locks);
        var early = await NewChainsAsync(Now, turns);
        var shortLived = await early.CreateAsync(new RefreshGrant("short", Now.AddMinutes(10)), Token);
        var longLived = await early.CreateAsync(new RefreshGrant("long", Now.AddDays(1)), Token);
        var later = new RedisRefreshChains(documents, protection, new FixedTime(Now.AddHours(1)), turns);

        Assert.Null(await later.ReadAsync(shortLived, Token));
        await later.SweepAsync(Token);

        Assert.Equal([longLived], await documents.IdsAsync(RedisRefreshChains.Kind, Token));
        Assert.Equal("long", (await later.ReadAsync(longLived, Token))!.RefreshToken);
    }

    // ---- the move of the files into Redis and back ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Queue_And_The_Chains_Move_Into_Redis_As_They_Are_And_Back_Without_Leaving_A_Copy_In_Redis()
    {
        var options = new SchedulingOptions { Path = directory };
        var files = new FileScheduledMailStore(Options.Create(options));
        var item = Item();
        var sent = Item(state: ScheduledState.Sending);
        await files.AddAsync(item, Mail, Token);
        await files.AddAsync(sent, Mail, Token);
        var fileChains = new FileRefreshChains(Options.Create(options), protection, new FixedTime(Now));
        var chain = await fileChains.CreateAsync(new RefreshGrant("refresh-1", Now.AddHours(8)), Token);
        var connection = await ConnectAsync();
        var documents = new RedisCasDocuments(connection, Options.Create(RedisOptions));
        var store = new RedisScheduledMailStore(documents, connection, Options.Create(RedisOptions), Options.Create(options), protection);
        var chains = new RedisRefreshChains(documents, protection, new FixedTime(Now));
        var migration = new SchedulingMigration(options, store, documents, NullLogger<SchedulingMigration>.Instance);

        Assert.Equal(3, await migration.ImportAsync(Token));

        Assert.Equal(2, (await store.ListAsync(Alice, Token)).Count);
        Assert.Equal(Mail, await store.ReadRawAsync(item.Id, Token));
        Assert.Equal(ScheduledState.Sending, (await store.GetAsync(Alice, sent.Id, Token))!.State);
        Assert.Equal("refresh-1", (await chains.ReadAsync(chain, Token))!.RefreshToken);
        Assert.Empty(Directory.GetFiles(directory, "*.json"));
        Assert.Empty(Directory.GetFiles(directory, "*.eml"));
        Assert.Empty(Directory.GetFiles(Path.Combine(directory, "chains"), "*.chain"));
        Assert.Equal(2, Directory.GetFiles(directory, "*.json.migrated").Length);
        Assert.Equal(0, await migration.ImportAsync(Token)); // nothing to do the second time

        Assert.Equal(3, await migration.ExportAsync(Token));

        Assert.Equal(2, (await files.ListAsync(Alice, Token)).Count);
        Assert.Equal(Mail, await files.ReadRawAsync(item.Id, Token));
        Assert.Equal("refresh-1", (await fileChains.ReadAsync(chain, Token))!.RefreshToken);
        Assert.Empty(await store.ListAsync(Alice, Token)); // a copy in Redis would be one that comes back
        Assert.Null(await store.ReadRawAsync(item.Id, Token));
        Assert.Null(await chains.ReadAsync(chain, Token));
        Assert.Equal(0, await migration.ExportAsync(Token));
    }

    [Fact]
    public async Task A_Missing_Directory_Is_Nothing_To_Move_And_Redis_Is_Not_Touched()
    {
        var connection = await ConnectAsync();
        var documents = new RedisCasDocuments(connection, Options.Create(RedisOptions));
        var options = new SchedulingOptions { Path = Path.Combine(directory, "none") };
        var store = new RedisScheduledMailStore(documents, connection, Options.Create(RedisOptions), Options.Create(options), protection);

        Assert.Equal(0, await new SchedulingMigration(options, store, documents, NullLogger<SchedulingMigration>.Instance).ImportAsync(Token));
        Assert.Empty(await documents.IdsAsync(RedisScheduledMailStore.Kind, Token));
    }

    /// <summary>Timers that never fire: a holder in this time does not renew its claim.</summary>
    private sealed class StalledTime : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Idle();

        private sealed class Idle : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
