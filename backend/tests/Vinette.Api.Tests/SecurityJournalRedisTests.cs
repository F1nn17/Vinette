using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Api.Tokens;
using Vinette.Api.TwoFactor;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;
using Vinette.Core.TwoFactor;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-341 against a real Redis: the wait for a replica, and the replay of the journal over documents that went back to an earlier state (what a failover to a replica that was behind
/// leaves), and then a real failover behind Sentinel with the replica cut off.
/// </summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class SecurityJournalRedisTests(RedisFixture redis) : IAsyncLifetime
{
    private const string Alice = "alice@vinette.test";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-journal-" + Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> owned = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var item in owned)
        {
            await item.DisposeAsync();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Accessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit) => Events.Add(audit);
    }

    private sealed record Instance(
        ConnectionMultiplexer Connection,
        RedisOptions Options,
        SecurityJournal Journal,
        RedisAppTokenStore Tokens,
        RedisTwoFactorStore Factors,
        RedisSessionStore Sessions,
        SecurityJournalReplay Replay,
        RedisReplicaBarrier Barrier,
        RedisPrimaryState Primary,
        Recorder Audit,
        HttpContext Http);

    private async Task<Instance> NewAsync(string connectionString, int? replicas = null, TimeSpan? timeout = null)
    {
        var options = new RedisOptions { ConnectionString = connectionString, KeyPrefix = $"journal-{Guid.NewGuid():N}:", SecurityWriteReplicas = replicas, SecurityWriteTimeout = timeout ?? TimeSpan.FromMilliseconds(300) };
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        var connection = SessionServices.ConnectRedis(options);
        var primary = new RedisPrimaryState();
        var barrier = new RedisReplicaBarrier(wrapped, primary);
        var audit = new Recorder();
        var http = new DefaultHttpContext();
        var file = new SecurityJournalFile(directory, TimeProvider.System);
        var journal = new SecurityJournal(file, barrier, primary, audit, new Accessor { HttpContext = http }, NullLogger<SecurityJournal>.Instance);
        var documents = new RedisCasDocuments(connection, wrapped);
        var tokens = new RedisAppTokenStore(documents, journal);
        var factors = new RedisTwoFactorStore(documents, journal);
        var sessions = new RedisSessionStore(connection, wrapped, Microsoft.Extensions.Options.Options.Create(new SessionLifetimeOptions()), new DataProtectionCredentialProtector(new EphemeralDataProtectionProvider()), journal);
        var replay = new SecurityJournalReplay(file, [tokens, factors, sessions], wrapped, TimeProvider.System, audit, NullLogger<SecurityJournalReplay>.Instance);
        owned.Add(connection);
        owned.Add(barrier);
        return new Instance(connection, options, journal, tokens, factors, sessions, replay, barrier, primary, audit, http);
    }

    private static AppTokenRecord Key(string id) => new(id, "script", AppTokenScope.Read, Alice, [1], [2], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), null, null);

    private static Session NewSession() => new(SessionId.Create(), Alice, new byte[] { 1 }, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, RememberMe: false, null);

    [Fact]
    public async Task Without_A_Replica_A_Wait_For_One_Times_Out_And_Is_Said_So()
    {
        var instance = await NewAsync(redis.ConnectionString, replicas: 1);

        var started = System.Diagnostics.Stopwatch.StartNew();
        var answer = await instance.Barrier.ConfirmAsync(null, Token);

        Assert.Equal(Confirmation.TimedOut, answer);
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task With_No_Replica_Configured_Or_Ever_Seen_Nothing_Is_Waited_For()
    {
        Assert.Equal(Confirmation.NotRequired, await (await NewAsync(redis.ConnectionString)).Barrier.ConfirmAsync(null, Token));
        Assert.Equal(Confirmation.NotRequired, await (await NewAsync(redis.ConnectionString, replicas: 0)).Barrier.ConfirmAsync(null, Token));
    }

    [Fact]
    public async Task A_Replica_That_Was_Seen_Is_Waited_For_Even_When_It_Is_Gone()
    {
        var instance = await NewAsync(redis.ConnectionString);
        instance.Primary.Observe("run", connectedReplicas: 1);
        instance.Primary.Observe("run", connectedReplicas: 0); // cut off: exactly the moment a write can be lost

        Assert.NotEqual(Confirmation.NotRequired, await instance.Barrier.ConfirmAsync(null, Token));
    }

    // The bytes and the version of a document, to put them back later: what a replica that was behind holds.
    private static async Task<Func<Task>> SnapshotAsync(Instance instance, string key)
    {
        var database = instance.Connection.GetDatabase();
        var fields = await database.HashGetAllAsync(key);
        return async () =>
        {
            _ = await database.KeyDeleteAsync(key);
            await database.HashSetAsync(key, fields);
        };
    }

    [Fact]
    public async Task A_Revoked_Key_That_Came_Back_Is_Revoked_Again_And_A_Later_Key_Stays()
    {
        var instance = await NewAsync(redis.ConnectionString);
        _ = await instance.Tokens.AddAsync(Key("aaaaaaaa"), 10, DateTimeOffset.UtcNow, Token);
        var part = instance.Tokens.MailboxPart(Alice);
        var restore = await SnapshotAsync(instance, $"{instance.Options.KeyPrefix}doc:app-tokens:{part}");
        Assert.True(await instance.Tokens.RemoveAsync(Alice, "aaaaaaaa", Token));
        await restore();
        Assert.NotNull(await instance.Tokens.FindAsync(part, "aaaaaaaa", Token));
        _ = await instance.Tokens.AddAsync(Key("bbbbbbbb"), 10, DateTimeOffset.UtcNow, Token);

        var first = await instance.Replay.ReplayAsync(Token);
        var second = await instance.Replay.ReplayAsync(Token);

        Assert.Null(await instance.Tokens.FindAsync(part, "aaaaaaaa", Token));
        Assert.NotNull(await instance.Tokens.FindAsync(part, "bbbbbbbb", Token));
        Assert.Equal((1, 0), (first.Applied, second.Applied));
        Assert.Contains(instance.Audit.Events, e => e.Type == "security.replay");
    }

    [Fact]
    public async Task A_Spent_Recovery_Code_That_Came_Back_Is_Spent_Again()
    {
        var instance = await NewAsync(redis.ConnectionString);
        _ = await instance.Factors.UpdateAsync(Alice, _ => TwoFactorRecord.Empty with { ProtectedTotpSecret = "sealed", RecoveryCodeHashes = ["x", "y"] }, Token);
        var restore = await SnapshotAsync(instance, $"{instance.Options.KeyPrefix}doc:two-factor:{RedisTwoFactorStore.IdOf(Alice)}");
        _ = await instance.Factors.UpdateAsync(Alice, r => r with { RecoveryCodeHashes = ["y"] }, Token);
        await restore();

        _ = await instance.Replay.ReplayAsync(Token);

        Assert.Equal(["y"], (await instance.Factors.GetAsync(Alice, Token)).RecoveryCodeHashes);
    }

    [Fact]
    public async Task A_Withdrawn_Trusted_Browser_That_Came_Back_Is_Withdrawn_Again()
    {
        var instance = await NewAsync(redis.ConnectionString);
        var documents = new RedisCasDocuments(instance.Connection, Microsoft.Extensions.Options.Options.Create(instance.Options));
        var devices = new Vinette.Api.Auth.RedisTrustedDeviceStore(documents, instance.Journal);
        var replay = new SecurityJournalReplay(new SecurityJournalFile(directory, TimeProvider.System), [devices], Microsoft.Extensions.Options.Options.Create(instance.Options), TimeProvider.System, instance.Audit, NullLogger<SecurityJournalReplay>.Instance);
        var device = new Vinette.Api.Auth.TrustedDevice("hash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), 0);
        await devices.UpdateAsync(Alice, _ => [device], Token);
        var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Vinette.Core.Mail.MailboxKey.Of(Alice))));
        var restore = await SnapshotAsync(instance, $"{instance.Options.KeyPrefix}doc:trusted-device:{id}");
        await devices.UpdateAsync(Alice, _ => [], Token);
        await restore();
        Assert.Single(await devices.GetAsync(Alice, Token));

        var result = await replay.ReplayAsync(Token);

        Assert.Empty(await devices.GetAsync(Alice, Token));
        Assert.Equal(1, result.Applied);
    }

    [Fact]
    public async Task Ended_Sessions_That_Came_Back_Are_Ended_Again()
    {
        var instance = await NewAsync(redis.ConnectionString);
        var ended = NewSession();
        var kept = NewSession();
        await instance.Sessions.AddAsync(ended, Token);
        var digest = RedisSessionStore.Digest(ended.Id);
        var key = $"{instance.Options.KeyPrefix}session:{digest}";
        var restore = await SnapshotAsync(instance, key);
        Assert.True(await instance.Sessions.RemoveAsync(ended.Id, Token));
        await restore();
        await instance.Sessions.AddAsync(kept, Token);

        _ = await instance.Replay.ReplayAsync(Token);

        Assert.Null(await instance.Sessions.GetAsync(ended.Id, Token));
        Assert.NotNull(await instance.Sessions.GetAsync(kept.Id, Token));
    }

    [Fact]
    public async Task After_A_Failover_That_Lost_A_Revocation_The_Replay_Revokes_It()
    {
        await using var cluster = await RedisSentinelCluster.StartAsync(Token);
        var instance = await NewAsync(cluster.ConnectionString);
        _ = await instance.Tokens.AddAsync(Key("cccccccc"), 10, DateTimeOffset.UtcNow, Token);
        await instance.Primary.ProbeAsync(instance.Connection, Token);
        var before = instance.Primary.RunId;
        // The key must be on the replica before it is cut off. A new replica is synchronised only some seconds after Sentinel lists it, so no fixed pause.
        using (var synced = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            synced.CancelAfter(TimeSpan.FromSeconds(60));
            while (await instance.Barrier.ConfirmAsync(null, synced.Token) != Confirmation.Confirmed)
            {
                await Task.Delay(250, synced.Token);
            }
        }

        await cluster.DetachReplicaAsync(Token);

        Assert.True(await instance.Tokens.RemoveAsync(Alice, "cccccccc", Token));
        Assert.Equal("unconfirmed", instance.Http.Response.Headers[SecurityJournal.ResponseHeader].ToString());
        await cluster.KillMasterAsync(Token);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        while (true)
        {
            await Task.Delay(500, limit.Token);
            try
            {
                await instance.Primary.ProbeAsync(instance.Connection, limit.Token);
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                continue; // no primary yet
            }

            if (instance.Primary.RunId is { } now && now != before)
            {
                break;
            }
        }

        var part = instance.Tokens.MailboxPart(Alice);
        Assert.NotNull(await instance.Tokens.FindAsync(part, "cccccccc", Token)); // lost, as ADR-0032 says
        _ = await instance.Replay.ReplayAsync(Token);
        Assert.Null(await instance.Tokens.FindAsync(part, "cccccccc", Token));
    }
}
