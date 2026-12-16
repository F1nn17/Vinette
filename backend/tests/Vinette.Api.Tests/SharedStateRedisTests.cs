using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Mail;
using Vinette.Api.Security;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// The state several instances share (ADR-0011) against a real Redis. An "instance" here is a set of objects with a connection of its own: what one
/// instance writes must count for the other, and the limits must hold when both ask at the same moment.
/// </summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class SharedStateRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string prefix = $"shared-{Guid.NewGuid():N}:";
    private readonly List<ConnectionMultiplexer> connections = [];
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-shared-test-" + Guid.NewGuid().ToString("N"));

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

    private sealed class Instance
    {
        public required RedisLoginAttempts Login { get; init; }

        public required RedisSendLimiter Send { get; init; }

        public required RedisDistributedLock Lock { get; init; }

        public required DistributedMailboxGate Gate { get; init; }
    }

    private async Task<Instance> StartAsync(
        string? connectionString = null,
        LoginRateLimitOptions? login = null,
        SendRateLimitOptions? send = null,
        TimeSpan? lockWait = null,
        TimeSpan? lockLease = null)
    {
        var configuration = ConfigurationOptions.Parse(connectionString ?? redis.ConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 500;
        configuration.SyncTimeout = 500;
        configuration.AsyncTimeout = 500;
        var connection = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(connection);
        var redisOptions = Options.Create(new RedisOptions { KeyPrefix = prefix });
        var shared = Options.Create(new SharedStateOptions { Store = SharedStoreKind.Redis, LockWait = lockWait ?? TimeSpan.FromSeconds(10), LockLease = lockLease ?? TimeSpan.FromSeconds(30) });
        var distributed = new RedisDistributedLock(connection, redisOptions, shared, TimeProvider.System);
        return new Instance
        {
            Login = new RedisLoginAttempts(connection, redisOptions, Options.Create(login ?? new LoginRateLimitOptions())),
            Send = new RedisSendLimiter(connection, redisOptions, Options.Create(send ?? new SendRateLimitOptions())),
            Lock = distributed,
            Gate = new DistributedMailboxGate(new MailboxGate(), distributed),
        };
    }

    [Fact]
    public async Task Failures_Counted_By_Two_Instances_Add_Up_To_One_Lock()
    {
        var a = await StartAsync();
        var b = await StartAsync();
        const string Address = "alice@vinette.test";
        const string Ip = "203.0.113.5";

        // The allowed number is five for one mailbox from one address: three here and two there are five.
        for (var i = 0; i < 3; i++)
        {
            await a.Login.RegisterFailureAsync(Address, Ip, Token);
        }

        Assert.Null(await b.Login.GetRetryAfterAsync(Address, Ip, Token));
        await b.Login.RegisterFailureAsync(Address, Ip, Token);
        await b.Login.RegisterFailureAsync(Address, Ip, Token);

        var waitA = await a.Login.GetRetryAfterAsync(Address, Ip, Token);
        var waitB = await b.Login.GetRetryAfterAsync(Address, Ip, Token);
        Assert.NotNull(waitA);
        Assert.NotNull(waitB);
        Assert.InRange(waitA.Value, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(61)); // the first lock is a minute
    }

    [Fact]
    public async Task A_Lock_Set_By_One_Instance_Turns_The_Other_Away_And_A_Success_Clears_It()
    {
        var a = await StartAsync();
        var b = await StartAsync();
        const string Address = "bob@vinette.test";
        const string Ip = "203.0.113.6";
        for (var i = 0; i < 5; i++)
        {
            await a.Login.RegisterFailureAsync(Address, Ip, Token);
        }

        Assert.NotNull(await b.Login.GetRetryAfterAsync(Address, Ip, Token));
        Assert.Null(await b.Login.GetRetryAfterAsync(Address, "198.51.100.9", Token)); // the owner, from another address, is not locked out (VIN-158)
        await b.Login.RegisterSuccessAsync(Address, Ip, Token);

        Assert.Null(await a.Login.GetRetryAfterAsync(Address, Ip, Token));
    }

    [Fact]
    public async Task A_Known_Device_Is_Let_Past_The_Lock_Of_The_Mailbox_As_A_Whole_On_Every_Instance()
    {
        var a = await StartAsync();
        var b = await StartAsync();
        const string Address = "erin@vinette.test";
        for (var i = 0; i < 60; i++)
        {
            await a.Login.RegisterFailureAsync(Address, $"198.51.100.{i / 5 + 1}", Token); // strangers, five each: no single address is locked by it
        }

        Assert.NotNull(await b.Login.GetRetryAfterAsync(Address, "203.0.113.50", Token));
        Assert.Null(await b.Login.GetRetryAfterAsync(Address, "203.0.113.50", Token, knownDevice: true));
    }

    [Fact]
    public async Task Another_Mailbox_Is_Not_Touched_By_Failures_Of_A_Mailbox()
    {
        var a = await StartAsync();
        for (var i = 0; i < 5; i++)
        {
            await a.Login.RegisterFailureAsync("carol@vinette.test", "203.0.113.7", Token);
        }

        Assert.Null(await a.Login.GetRetryAfterAsync("dave@vinette.test", "203.0.113.8", Token));
    }

    [Fact]
    public async Task The_Send_Limit_Is_Shared_By_Two_Instances()
    {
        var limits = new SendRateLimitOptions { MessagesPerHour = 3, RecipientsPerHour = 0, MessagesPerDay = 0, RecipientsPerDay = 0 };
        var a = await StartAsync(send: limits);
        var b = await StartAsync(send: limits);
        const string Mailbox = "alice@vinette.test";

        Assert.Null(await a.Send.TryAcquireAsync(Mailbox, 1, Token));
        Assert.Null(await b.Send.TryAcquireAsync(Mailbox, 1, Token));
        Assert.Null(await a.Send.TryAcquireAsync(Mailbox, 1, Token));

        var refused = await b.Send.TryAcquireAsync(Mailbox, 1, Token);

        Assert.NotNull(refused);
        Assert.InRange(refused.Value, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
    }

    [Fact]
    public async Task Of_Many_Sends_At_The_Same_Moment_From_Two_Instances_Exactly_The_Limit_Gets_Through()
    {
        var limits = new SendRateLimitOptions { MessagesPerHour = 7, RecipientsPerHour = 0, MessagesPerDay = 0, RecipientsPerDay = 0 };
        var a = await StartAsync(send: limits);
        var b = await StartAsync(send: limits);

        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => (i % 2 == 0 ? a : b).Send.TryAcquireAsync("racer@vinette.test", 1, Token).AsTask()));

        Assert.Equal(7, answers.Count(wait => wait is null));
    }

    [Fact]
    public async Task A_Question_Without_Writing_Does_Not_Use_Up_The_Limit_And_Recipients_Count()
    {
        var limits = new SendRateLimitOptions { MessagesPerHour = 0, RecipientsPerHour = 5, MessagesPerDay = 0, RecipientsPerDay = 0 };
        var a = await StartAsync(send: limits);
        var b = await StartAsync(send: limits);
        const string Mailbox = "erin@vinette.test";

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await a.Send.CheckAsync(Mailbox, 5, Token));
        }

        Assert.Null(await a.Send.TryAcquireAsync(Mailbox, 4, Token));
        Assert.NotNull(await b.Send.CheckAsync(Mailbox, 2, Token)); // 4 + 2 > 5
        Assert.Null(await b.Send.CheckAsync(Mailbox, 1, Token));
    }

    [Fact]
    public async Task A_Lock_Is_Held_By_One_Instance_At_A_Time()
    {
        var a = await StartAsync(lockWait: TimeSpan.FromSeconds(1));
        var b = await StartAsync(lockWait: TimeSpan.FromSeconds(1));

        await using (await a.Lock.AcquireAsync("thing", Token))
        {
            _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => b.Lock.AcquireAsync("thing", Token));
        }

        await using var later = await b.Lock.AcquireAsync("thing", Token); // let go: the other gets it
    }

    private IDatabase Database => connections[0].GetDatabase();

    private RedisKey LockKey(string name) => prefix + "lock:" + Vinette.Api.Sessions.RedisSessionStore.Digest(name.ToLowerInvariant());

    [Fact]
    public async Task A_Lock_Is_Renewed_While_It_Is_Held_Longer_Than_The_Lease()
    {
        var a = await StartAsync(lockWait: TimeSpan.FromMilliseconds(300), lockLease: TimeSpan.FromSeconds(1));
        var b = await StartAsync(lockWait: TimeSpan.FromMilliseconds(300), lockLease: TimeSpan.FromSeconds(1));

        await using var held = await a.Lock.AcquireAsync("long", Token);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Token); // two leases and more

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => b.Lock.AcquireAsync("long", Token));
        Assert.False(held.Lost.IsCancellationRequested);
        await held.EnsureHeldAsync(Token);
    }

    [Fact]
    public async Task A_Holder_Whose_Lock_Was_Taken_Over_Is_Told_And_May_Not_Write()
    {
        var a = await StartAsync(lockLease: TimeSpan.FromSeconds(30));

        await using var held = await a.Lock.AcquireAsync("taken", Token);
        _ = await Database.StringSetAsync(LockKey("taken"), "another-holder"); // what a takeover after a stall looks like

        // Asked right before a write, long before the next renewal: no.
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => held.EnsureHeldAsync(Token));
        Assert.True(held.Lost.IsCancellationRequested);
        Assert.Equal("another-holder", (string?)await Database.StringGetAsync(LockKey("taken"))); // and what it lets go of is not the other's
        await held.DisposeAsync();
        Assert.Equal("another-holder", (string?)await Database.StringGetAsync(LockKey("taken")));
    }

    [Fact]
    public async Task The_Renewal_Notices_A_Lost_Lock_Without_Being_Asked()
    {
        var a = await StartAsync(lockLease: TimeSpan.FromMilliseconds(600));

        await using var held = await a.Lock.AcquireAsync("quiet", Token);
        _ = await Database.KeyDeleteAsync(LockKey("quiet")); // the lease ran out, nobody has it yet

        await Task.Delay(TimeSpan.FromSeconds(1), Token);

        Assert.True(held.Lost.IsCancellationRequested);
    }

    [Fact]
    public async Task Changes_Made_Under_The_Lock_By_Two_Instances_Are_Not_Lost()
    {
        var a = await StartAsync();
        var b = await StartAsync();
        var value = 0;

        await Task.WhenAll(Enumerable.Range(0, 30).Select(async i =>
        {
            var instance = i % 2 == 0 ? a : b;
            await using var turn = await instance.Lock.AcquireAsync("counter", Token);
            var read = value;
            await Task.Delay(5, Token); // the window in which an unguarded update would be lost
            value = read + 1;
        }));

        Assert.Equal(30, value);
    }

    [Fact]
    public async Task The_Turn_Of_A_Mailbox_Is_Taken_By_One_Request_At_A_Time_Across_Instances()
    {
        var a = await StartAsync();
        var b = await StartAsync();
        var inside = 0;
        var most = 0;

        await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            await using var turn = await (i % 2 == 0 ? a : b).Gate.EnterAsync("alice@vinette.test", Token);
            var now = Interlocked.Increment(ref inside);
            most = Math.Max(most, now);
            await Task.Delay(5, Token);
            _ = Interlocked.Decrement(ref inside);
        }));

        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Settings_Changed_At_The_Same_Moment_By_Two_Instances_Are_All_Kept()
    {
        var a = await StartAsync();
        var b = await StartAsync();
        FileUserSettingsStore Store(Instance instance) =>
            new(Options.Create(new SettingsOptions { Path = directory }), NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System, instance.Lock);
        using var storeA = Store(a);
        using var storeB = Store(b);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            (i % 2 == 0 ? storeA : storeB).UpdateAsync(
                "alice@vinette.test",
                settings => settings with { LabelColors = new Dictionary<string, string>(settings.LabelColors) { ["label" + i] = "work" } },
                Token)));

        var kept = await storeA.GetAsync("alice@vinette.test", Token);
        Assert.Equal(20, kept.LabelColors.Count);
    }

    [Fact]
    public async Task When_The_Shared_State_Is_Away_What_It_Guards_Is_Refused_Not_Let_Through()
    {
        var gone = await StartAsync("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300");

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.Login.GetRetryAfterAsync("alice@vinette.test", "203.0.113.5", Token).AsTask());
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.Login.RegisterFailureAsync("alice@vinette.test", "203.0.113.5", Token).AsTask());
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.Send.TryAcquireAsync("alice@vinette.test", 1, Token).AsTask());
        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => gone.Lock.AcquireAsync("x", Token));
    }

    [Fact]
    public void Redis_As_The_Shared_Store_Needs_The_Connection_And_A_Lease_Longer_Than_The_Wait()
    {
        var withoutConnection = new SharedStateOptionsValidator(Options.Create(new RedisOptions()));
        var withConnection = new SharedStateOptionsValidator(Options.Create(new RedisOptions { ConnectionString = "redis:6379" }));

        Assert.True(withoutConnection.Validate(null, new SharedStateOptions { Store = SharedStoreKind.Redis }).Failed);
        Assert.True(withoutConnection.Validate(null, new SharedStateOptions()).Succeeded); // in memory: nothing is needed
        Assert.True(withConnection.Validate(null, new SharedStateOptions { Store = SharedStoreKind.Redis }).Succeeded);
        Assert.True(withConnection.Validate(null, new SharedStateOptions { Store = SharedStoreKind.Redis, LockWait = TimeSpan.FromSeconds(30), LockLease = TimeSpan.FromSeconds(20) }).Failed);
    }

    [Fact]
    public void The_Application_Uses_Redis_For_The_Shared_State_When_Told_To_And_Memory_Otherwise()
    {
        using var shared = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Shared:Store", "Redis");
            b.UseSetting("Redis:ConnectionString", redis.ConnectionString);
            b.UseSetting("Redis:KeyPrefix", prefix);
        });
        using var alone = new WebApplicationFactory<Program>();

        Assert.IsType<RedisLoginAttempts>(shared.Services.GetRequiredService<ILoginAttempts>());
        Assert.IsType<RedisSendLimiter>(shared.Services.GetRequiredService<ISendLimiter>());
        Assert.IsType<RedisDistributedLock>(shared.Services.GetRequiredService<IDistributedLock>());
        Assert.IsType<DistributedMailboxGate>(shared.Services.GetRequiredService<IMailboxGate>());
        Assert.IsType<LoginAttemptTracker>(alone.Services.GetRequiredService<ILoginAttempts>());
        Assert.IsType<SendRateLimiter>(alone.Services.GetRequiredService<ISendLimiter>());
        Assert.IsType<NoDistributedLock>(alone.Services.GetRequiredService<IDistributedLock>());
        Assert.IsType<MailboxGate>(alone.Services.GetRequiredService<IMailboxGate>());
    }

    [Fact]
    public void The_Application_Does_Not_Start_With_Redis_As_The_Shared_Store_And_No_Connection()
    {
        using var broken = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting("Shared:Store", "Redis"));

        _ = Assert.ThrowsAny<Exception>(() => broken.Services);
    }
}
