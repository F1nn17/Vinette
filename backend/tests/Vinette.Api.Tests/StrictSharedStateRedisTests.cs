using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Mail;
using Vinette.Api.Oidc;
using Vinette.Api.Scheduling;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Settings;
using Vinette.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// What ADR-0014, 0017, 0018 and 0019 promise, against a real Redis and several "instances" (each with a connection and a lock of its own, and files in one
/// shared directory): the limits hold when instances meet at the same moment, a lock held by one keeps the others out, and with Redis away nothing is written.
/// </summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class StrictSharedStateRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string prefix = $"strict-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];
    private readonly List<IDisposable> disposables = [];
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-strict-test-" + Guid.NewGuid().ToString("N"));
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }

        foreach (var item in disposables)
        {
            item.Dispose();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private async Task<RedisDistributedLock> NewLockAsync(string? connectionString = null, TimeSpan? wait = null)
    {
        var configuration = ConfigurationOptions.Parse(connectionString ?? redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 500;
        configuration.SyncTimeout = 500;
        configuration.AsyncTimeout = 500;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        return new RedisDistributedLock(
            connection,
            Options.Create(new RedisOptions { KeyPrefix = prefix }),
            Options.Create(new SharedStateOptions { Store = SharedStoreKind.Redis, LockWait = wait ?? TimeSpan.FromSeconds(20), LockLease = TimeSpan.FromSeconds(30) }),
            TimeProvider.System);
    }

    private FileScheduledMailStore NewStore() => new(Options.Create(new SchedulingOptions { Path = directory }));

    private FileRefreshChains NewChains(RefreshTurns turns) =>
        new(Options.Create(new SchedulingOptions { Path = directory }), protection, TimeProvider.System, turns);

    private ScheduledMailService NewService(RedisDistributedLock locks, RefreshTurns turns, FileRefreshChains chains, int max) =>
        new(
            NewStore(),
            new MimeMessageComposer(TimeProvider.System),
            null!,
            null!,
            null!,
            protection,
            Options.Create(new SchedulingOptions { Path = directory, MaxPerMailbox = max }),
            NullLogger<ScheduledMailService>.Instance,
            TimeProvider.System,
            mailboxGate: new DistributedMailboxGate(new MailboxGate(), locks),
            refreshChains: chains,
            refreshTurns: turns);

    private static OutgoingMessage Message() => new(
        new MailAddressInfo("Me", "me@vinette.test"),
        [new MailAddressInfo("Anna", "anna@example.org")],
        [],
        [],
        "Hello",
        "Hi there",
        null,
        []);

    private static readonly MailCredentials Password = new("session-1", "me@vinette.test", "very-secret-pw");

    private static MailCredentials Sso(string chain) =>
        new("session-sso", "me@vinette.test", "access", null, MailAuthKind.OAuth, null, DateTimeOffset.UtcNow.AddHours(8), chain);

    [Fact]
    public async Task Two_Instances_Changing_One_Users_Settings_At_Once_Lose_Nothing()
    {
        var path = Path.Combine(directory, "settings");
        SettingsOptions Settings() => new() { Path = path };
        var one = new FileUserSettingsStore(Options.Create(Settings()), NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System, await NewLockAsync());
        var two = new FileUserSettingsStore(Options.Create(Settings()), NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System, await NewLockAsync());
        disposables.AddRange([one, two]);

        await Task.WhenAll(Enumerable.Range(0, 24).Select(i =>
            Task.Run(() => (i % 2 == 0 ? one : two).UpdateAsync("alice@vinette.test", s => s.WithLabel("Label" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture), "work"), Token), Token)));

        var saved = await one.GetAsync("alice@vinette.test", Token);
        Assert.Equal(24, saved.Labels.Count); // every change is in the document: none overwrote another
    }

    [Fact]
    public async Task Two_Instances_Scheduling_At_Once_Never_Pass_The_Limit_Of_A_Mailbox()
    {
        var locksOne = await NewLockAsync();
        var locksTwo = await NewLockAsync();
        var turnsOne = new RefreshTurns(locksOne);
        var turnsTwo = new RefreshTurns(locksTwo);
        var one = NewService(locksOne, turnsOne, NewChains(turnsOne), max: 3);
        var two = NewService(locksTwo, turnsTwo, NewChains(turnsTwo), max: 3);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            try
            {
                _ = await Task.Run(() => (i % 2 == 0 ? one : two).ScheduleAsync(Password, Message(), DateTimeOffset.UtcNow.AddHours(1), Token), Token);
                return true;
            }
            catch (ScheduleRefusedException refused) when (refused.Reason == ScheduleRefusal.TooMany)
            {
                return false;
            }
        }));

        Assert.Equal(3, results.Count(r => r)); // exactly the limit, with the password mode as it was
        Assert.Equal(3, (await NewStore().ListAsync(Password.Address, Token)).Count);
    }

    [Fact]
    public async Task A_Sign_Out_Holding_The_Chain_On_One_Instance_Keeps_A_Schedule_On_Another_Waiting_Until_The_Chain_Is_Gone()
    {
        var locksOne = await NewLockAsync();
        var locksTwo = await NewLockAsync();
        var turnsOne = new RefreshTurns(locksOne);
        var turnsTwo = new RefreshTurns(locksTwo);
        var chainsOne = NewChains(turnsOne);
        var chain = await chainsOne.CreateAsync(new RefreshGrant("refresh", DateTimeOffset.UtcNow.AddHours(8)), Token);
        var scheduler = NewService(locksTwo, turnsTwo, NewChains(turnsTwo), max: 5);

        var signOut = await turnsOne.EnterAsync(chain, Token); // the sign-out is between "nothing waits on it" and the removal
        var scheduling = scheduler.ScheduleAsync(Sso(chain), Message(), DateTimeOffset.UtcNow.AddHours(1), Token);
        await Task.Delay(500, Token);
        Assert.False(scheduling.IsCompleted); // the other instance waits for the lock in Redis

        await chainsOne.DeleteAsync(chain, Token);
        await signOut.DisposeAsync();

        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => scheduling);
        Assert.Equal(ScheduleRefusal.TooLate, refused.Reason);
        Assert.Empty(await NewStore().ListAsync(Password.Address, Token));
    }

    [Fact]
    public async Task The_Sweep_Of_One_Instance_Waits_For_A_Renewal_On_Another_And_Leaves_The_Renewed_Chain()
    {
        var locksOne = await NewLockAsync();
        var locksTwo = await NewLockAsync();
        var turnsOne = new RefreshTurns(locksOne);
        var turnsTwo = new RefreshTurns(locksTwo);
        var rotating = NewChains(turnsOne);
        var sweeping = NewChains(turnsTwo);
        var chain = await rotating.CreateAsync(new RefreshGrant("old", DateTimeOffset.UtcNow.AddMinutes(2)), Token);
        // Make the grant look run out to the sweeper: the file is a valid one, the time the grant lives to has passed for a reader with a later clock.
        var later = new FileRefreshChains(Options.Create(new SchedulingOptions { Path = directory }), protection, new FixedTime(DateTimeOffset.UtcNow.AddHours(1)), turnsTwo);

        var rotation = await turnsOne.EnterAsync(chain, Token);
        var sweep = later.SweepAsync(Token);
        await Task.Delay(500, Token);
        Assert.False(sweep.IsCompleted);

        Assert.True(await rotating.WriteAsync(chain, new RefreshGrant("new", DateTimeOffset.UtcNow.AddHours(9)), Token)); // renewed under the lock
        await rotation.DisposeAsync();
        await sweep;

        Assert.Equal("new", (await sweeping.ReadAsync(chain, Token))!.RefreshToken);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task With_Redis_Away_Nothing_Is_Scheduled_And_No_Chain_Is_Touched()
    {
        var gone = await NewLockAsync("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300", wait: TimeSpan.FromSeconds(1));
        var turns = new RefreshTurns(gone);
        var chains = NewChains(turns);
        var chain = await chains.CreateAsync(new RefreshGrant("refresh", DateTimeOffset.UtcNow.AddHours(8)), Token);
        var service = NewService(gone, turns, chains, max: 5);

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => service.ScheduleAsync(Password, Message(), DateTimeOffset.UtcNow.AddHours(1), Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => service.ScheduleAsync(Sso(chain), Message(), DateTimeOffset.UtcNow.AddHours(1), Token));
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => turns.EnterAsync(chain, Token));

        Assert.Empty(await NewStore().ListAsync(Password.Address, Token));
        Assert.NotNull(await chains.ReadAsync(chain, Token)); // the chain is where it was
    }
}
