using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Api.Tokens;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-275 (audit of 2026-12-20, step 1 of A01): the limits of app tokens are counted in one place whatever the instance (N-03), tokens that ran out are removed with the password
/// they hold (N-07), tokens in files refuse to run next to other instances (N-01; VIN-276 added the Redis store that lifts it), and the lost-update races of the token files stay written
/// down as skipped tests, run against the Redis store in <see cref="RedisCasStoresTests"/>.
/// </summary>
public sealed class AppTokenHardeningTests : IDisposable
{
    private const string Alice = "alice@vinette.test";

    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-tokens-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime clock = new(Start);
    private readonly List<FileAppTokenStore> stores = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var store in stores)
        {
            store.Dispose();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private FileAppTokenStore NewStore()
    {
        var store = new FileAppTokenStore(Options.Create(new SettingsOptions { Path = directory }));
        stores.Add(store);
        return store;
    }

    private static AppTokenRecord Record(string id, DateTimeOffset expires, string address = Alice, byte password = 1, AppTokenWebhook? webhook = null) =>
        new(id, "script " + id, AppTokenScope.Read, address, [password], [7], Start, expires, null, webhook);

    private AppTokenService NewService(FileAppTokenStore store, IAppTokenLimiter? limiter = null, int perMinute = 120) =>
        new(
            store,
            new PlainProtector(),
            Options.Create(new AppTokensOptions { Enabled = true, MaxRequestsPerMinute = perMinute, MaxFailuresPerMinutePerIp = 3 }),
            limiter ?? new InMemoryAppTokenLimiter(clock),
            new NoAudit(),
            clock);

    // ---- the limits (N-03) -------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_121st_Request_Of_A_Token_In_A_Minute_Is_Refused_With_The_Wait()
    {
        var service = NewService(NewStore());
        for (var i = 1; i <= 120; i++)
        {
            Assert.True((await service.AllowRequestAsync("tok-1", Token)).Allowed, $"request {i}");
        }

        var refused = await service.AllowRequestAsync("tok-1", Token);

        Assert.False(refused.Allowed);
        Assert.InRange(refused.RetryAfterSeconds, 1, 60);
        Assert.True((await service.AllowRequestAsync("tok-2", Token)).Allowed); // another token has its own count
    }

    [Fact]
    public async Task The_Count_Starts_Again_With_The_Next_Minute()
    {
        var service = NewService(NewStore(), perMinute: 2);
        _ = await service.AllowRequestAsync("tok-1", Token);
        _ = await service.AllowRequestAsync("tok-1", Token);
        Assert.False((await service.AllowRequestAsync("tok-1", Token)).Allowed);

        clock.Advance(TimeSpan.FromSeconds(60));

        Assert.True((await service.AllowRequestAsync("tok-1", Token)).Allowed);
    }

    [Fact]
    public async Task A_Client_Address_Is_Blocked_After_Its_Wrong_Tokens_And_Looking_Does_Not_Count()
    {
        var service = NewService(NewStore()); // three wrong tokens a minute
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await service.CheckBlockedAsync("203.0.113.7", Token)).Allowed); // peeking never counts
        }

        Assert.True((await service.AllowFailureAsync("203.0.113.7", Token)).Allowed);
        Assert.True((await service.AllowFailureAsync("203.0.113.7", Token)).Allowed);
        Assert.True((await service.AllowFailureAsync("203.0.113.7", Token)).Allowed);
        Assert.False((await service.AllowFailureAsync("203.0.113.7", Token)).Allowed);

        Assert.False((await service.CheckBlockedAsync("203.0.113.7", Token)).Allowed);
        Assert.True((await service.CheckBlockedAsync("203.0.113.8", Token)).Allowed);
    }

    [Fact]
    public async Task The_Password_Step_Allows_Five_Tries_A_Minute_Per_Mailbox_Whatever_The_Case_Of_The_Address()
    {
        var service = NewService(NewStore());
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await service.AllowPasswordTryAsync(i % 2 == 0 ? Alice : Alice.ToUpperInvariant(), Token)).Allowed);
        }

        Assert.False((await service.AllowPasswordTryAsync(Alice, Token)).Allowed);
        Assert.True((await service.AllowPasswordTryAsync("bob@vinette.test", Token)).Allowed);
    }

    [Fact]
    public async Task A_Full_Table_Refuses_New_Names_Without_Forgetting_The_Counts_Of_The_Others()
    {
        var limiter = new InMemoryAppTokenLimiter(clock);
        _ = await limiter.HitAsync("req", "known", 1, Token);
        for (var i = 0; i < InMemoryAppTokenLimiter.MaxNames; i++)
        {
            _ = await limiter.HitAsync("req", "name-" + i, 1_000, Token);
        }

        Assert.False((await limiter.HitAsync("req", "one-name-too-many", 1_000, Token)).Allowed); // refused, not let through
        Assert.False((await limiter.HitAsync("req", "known", 1, Token)).Allowed); // the table was not wiped: its count is still there

        clock.Advance(TimeSpan.FromSeconds(60)); // the counters of the past minute are dropped to make room
        Assert.True((await limiter.HitAsync("req", "one-name-too-many", 1_000, Token)).Allowed);
    }

    // ---- the ban next to other instances (N-01 until VIN-276) --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(true, DocumentStoreKind.File, SharedStoreKind.Redis, false)]
    [InlineData(true, DocumentStoreKind.File, SharedStoreKind.InMemory, true)]
    [InlineData(false, DocumentStoreKind.File, SharedStoreKind.Redis, true)]
    [InlineData(false, DocumentStoreKind.File, SharedStoreKind.InMemory, true)]
    [InlineData(true, DocumentStoreKind.Redis, SharedStoreKind.Redis, true)] // VIN-276: the Redis store lifts the ban
    [InlineData(true, DocumentStoreKind.Redis, SharedStoreKind.InMemory, false)] // but the limits must be shared too
    public void Tokens_In_Files_Cannot_Be_Switched_On_Next_To_Other_Instances_And_Tokens_In_Redis_Need_Shared_Limits(bool enabled, DocumentStoreKind documents, SharedStoreKind store, bool accepted)
    {
        var validator = new AppTokensOptionsValidator(Options.Create(new SharedStateOptions { Store = store }), Options.Create(new RedisOptions { ConnectionString = "localhost:6379" }));

        var result = validator.Validate(null, new AppTokensOptions { Enabled = enabled, Store = documents });

        Assert.Equal(accepted, result.Succeeded);
        if (!accepted)
        {
            Assert.Contains("AppTokens:", result.FailureMessage, StringComparison.Ordinal);
            Assert.Contains("Shared:Store", result.FailureMessage, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_Redis_Store_Of_Tokens_Needs_The_Redis_Connection()
    {
        var validator = new AppTokensOptionsValidator(Options.Create(new SharedStateOptions { Store = SharedStoreKind.Redis }), Options.Create(new RedisOptions()));

        var result = validator.Validate(null, new AppTokensOptions { Enabled = true, Store = DocumentStoreKind.Redis });

        Assert.False(result.Succeeded);
        Assert.Contains("Redis:ConnectionString", result.FailureMessage, StringComparison.Ordinal);
    }

    // ---- tokens that ran out (N-07) ----------------------------------------------------------------------------------------------------------------------

    private ExpiredTokenSweeper NewSweeper(FileAppTokenStore store, FakeGateway? gateway = null, NoAudit? audit = null) =>
        new(
            store,
            gateway ?? new FakeGateway(),
            new InMemoryNotificationCursors(),
            NewService(store),
            Options.Create(new AppTokensOptions { Enabled = false, ExpiredSweepInterval = TimeSpan.FromMinutes(1) }),
            audit ?? new NoAudit(),
            clock,
            NullLogger<ExpiredTokenSweeper>.Instance);

    private string[] Files() => Directory.GetFiles(Path.Combine(directory, "app-tokens"), "*.json");

    [Fact]
    public async Task A_Mailbox_With_Only_An_Ended_Token_Loses_Its_File_After_The_Grace_And_A_Restart_Does_The_Same()
    {
        var first = NewStore();
        _ = await first.AddAsync(Record("a1a1a1a1", Start.AddMinutes(30)), 10, Start, Token);
        _ = Assert.Single(Files());

        // Still live, and just ended but within the grace: kept.
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(0, await NewSweeper(first).SweepAsync(Token));
        _ = Assert.Single(Files());

        // The process restarts (new store, new sweeper on the same directory) after the grace: the first sweep at start removes it.
        clock.Advance(ExpiredTokenSweeper.Grace + TimeSpan.FromSeconds(1));
        var restarted = NewStore();
        using var sweeper = NewSweeper(restarted);
        await sweeper.StartAsync(Token);
        await WaitUntilAsync(() => Files().Length == 0);
        await sweeper.StopAsync(Token);

        Assert.Empty(Files());
        Assert.Empty(await restarted.ListAsync(Alice, Token));
    }

    [Fact]
    public async Task The_Sweep_Keeps_Live_Tokens_Lets_Go_Of_The_Ended_Ones_And_Can_Be_Repeated()
    {
        var store = NewStore();
        _ = await store.AddAsync(Record("11111111", Start.AddHours(1)), 10, Start, Token);
        _ = await store.AddAsync(Record("22222222", Start.AddHours(48)), 10, Start, Token);
        _ = await store.AddAsync(Record("33333333", Start.AddHours(1), "bob@vinette.test"), 10, Start, Token);
        var gateway = new FakeGateway();
        var audit = new NoAudit();
        clock.Advance(TimeSpan.FromHours(2));
        var sweeper = NewSweeper(store, gateway, audit);

        Assert.Equal(2, await sweeper.SweepAsync(Token));
        Assert.Equal(0, await sweeper.SweepAsync(Token)); // repeating finds nothing

        Assert.Equal(["22222222"], (await store.ListAsync(Alice, Token)).Select(t => t.Id));
        Assert.Empty(await store.ListAsync("bob@vinette.test", Token));
        Assert.Equal(2, gateway.Released.Count);
        Assert.All(gateway.Released, id => Assert.StartsWith("tok-", id, StringComparison.Ordinal));
        Assert.Equal(2, audit.Events.Count(e => e is { Type: "token.revoke" } && e.Details!["reason"] == "expired"));
        Assert.DoesNotContain(audit.Events, e => e.Details is not null && e.Details.Values.Any(v => v.Contains("script", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_Damaged_Document_Does_Not_Stop_The_Sweep_Loop()
    {
        var store = NewStore();
        _ = await store.AddAsync(Record("11111111", Start.AddMinutes(5)), 10, Start, Token);
        await File.WriteAllTextAsync(Files().Single(), "{ broken", Token);

        await Assert.ThrowsAsync<AppTokensUnavailableException>(() => NewSweeper(store).SweepAsync(Token));
        clock.Advance(TimeSpan.FromHours(1));
        using var sweeper = NewSweeper(store);
        await sweeper.StartAsync(Token); // logs and goes on; does not throw out of the host
        await sweeper.StopAsync(Token);

        Assert.Equal("{ broken", await File.ReadAllTextAsync(Files().Single(), Token)); // the damaged file is left for the administrator
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(25, Token);
        }
    }

    // ---- the races of the files of two instances (N-01): files stay one-instance-only (the ban above); the Redis store refuses them (RedisCasStoresTests). --------

    private const string KnownGap = "Files: one instance only (ADR-0032). The same races run against Redis in RedisCasStoresTests.";

    /// <summary>Instance A reads the document and waits; instance B does its change and finishes; then A goes on with what it read.</summary>
    private static async Task StaleAsync(FileAppTokenStore a, Func<Task> meanwhile, Func<Task> staleChange)
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.AfterRead = async () =>
        {
            read.TrySetResult();
            await go.Task;
        };
        var stale = Task.Run(staleChange, Token);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        a.AfterRead = null;
        await meanwhile();
        go.SetResult();
        await stale;
    }

    [Fact(Skip = KnownGap)]
    public async Task A_Revoked_Token_Stays_Revoked_When_Another_Instance_Records_Its_Use()
    {
        var a = NewStore();
        var b = NewStore();
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1)), 10, Start, Token);

        await StaleAsync(a, () => b.RemoveAsync(Alice, "11111111", Token), () => a.UpdateAsync(Alice, "11111111", t => t with { LastUsedAt = Start }, Token));

        Assert.Null(await NewStore().FindAsync(a.MailboxPart(Alice), "11111111", Token));
    }

    [Fact(Skip = KnownGap)]
    public async Task Two_Instances_Cannot_Both_Make_The_Last_Token_Of_A_Mailbox()
    {
        var a = NewStore();
        var b = NewStore();
        AddTokenResult fromA = default, fromB = default;

        await StaleAsync(
            a,
            async () => fromB = await b.AddAsync(Record("22222222", Start.AddDays(1)), 1, Start, Token),
            async () => fromA = await a.AddAsync(Record("11111111", Start.AddDays(1)), 1, Start, Token));

        var kept = await NewStore().ListAsync(Alice, Token);
        Assert.Single(kept);
        Assert.Contains(AddTokenResult.TooMany, new[] { fromA, fromB }); // not "added" twice with one of them silently gone
    }

    [Fact(Skip = KnownGap)]
    public async Task A_New_Password_Given_By_One_Instance_Is_Not_Overwritten_By_Another_Instances_Late_Write()
    {
        var a = NewStore();
        var b = NewStore();
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1), password: 1), 10, Start, Token);

        await StaleAsync(
            a,
            () => b.UpdateAsync(Alice, "11111111", t => t with { ProtectedPassword = [2] }, Token),
            () => a.UpdateAsync(Alice, "11111111", t => t with { LastUsedAt = Start }, Token));

        Assert.Equal([2], (await NewStore().ListAsync(Alice, Token)).Single().ProtectedPassword);
    }

    [Fact(Skip = KnownGap)]
    public async Task A_Webhook_Changed_By_The_User_Is_Not_Replaced_By_The_Switch_Off_Of_The_Old_One_Made_On_Another_Instance()
    {
        var a = NewStore();
        var b = NewStore();
        var old = new AppTokenWebhook("https://old.example/hook", [1], false, false, Start);
        var fresh = new AppTokenWebhook("https://new.example/hook", [2], false, false, Start);
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1), webhook: old), 10, Start, Token);

        await StaleAsync(
            a,
            () => b.UpdateAsync(Alice, "11111111", t => t with { Webhook = fresh }, Token),
            () => a.UpdateAsync(Alice, "11111111", t => t.Webhook is null ? t : t with { Webhook = t.Webhook with { DisabledAt = Start } }, Token));

        var kept = (await NewStore().ListAsync(Alice, Token)).Single().Webhook;
        Assert.Equal("https://new.example/hook", kept?.Url);
        Assert.Null(kept?.DisabledAt);
    }

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class PlainProtector : ICredentialProtector
    {
        public ReadOnlyMemory<byte> Protect(string password) => System.Text.Encoding.UTF8.GetBytes(password);

        public string Unprotect(ReadOnlyMemory<byte> protectedPassword) => System.Text.Encoding.UTF8.GetString(protectedPassword.Span);
    }

    private sealed class NoAudit : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }
    }

    private sealed class FakeGateway : IMailGateway
    {
        public List<string> Released { get; } = [];

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true) =>
            throw new NotSupportedException();

        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken)
        {
            Released.Add(sessionId);
            return Task.CompletedTask;
        }
    }
}
