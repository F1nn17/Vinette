using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>VIN-341: the replay of the journal and the wait for a replica, without a Redis server.</summary>
public sealed class SecurityJournalReplayTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-replay-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit) => Events.Add(audit);
    }

    /// <summary>Covers token revocation only; answers by the value of the record.</summary>
    private sealed class Store : ISecurityReplay
    {
        public List<string> Seen { get; } = [];

        public bool Covers(string op) => op == SecurityOps.TokenRevoke;

        public Task<ReplayOutcome> ReplayAsync(SecurityRecord record, CancellationToken cancellationToken)
        {
            Seen.Add(record.Value);
            return record.Value switch
            {
                "applied" => Task.FromResult(ReplayOutcome.Applied),
                "held" => Task.FromResult(ReplayOutcome.HeldBack),
                "damaged" => throw new InvalidDataException(),
                "away" => throw new TimeoutException(),
                "wrapped" => throw new InvalidOperationException("wrapped", new SharedStateUnavailableException("away", new TimeoutException())),
                _ => Task.FromResult(ReplayOutcome.Unchanged),
            };
        }
    }

    private (SecurityJournalReplay Replay, Store Store, Recorder Audit) Make(params string[] values)
    {
        var file = new SecurityJournalFile(directory, TimeProvider.System);
        file.Append([.. values.Select(v => new SecurityRecord(SecurityOps.TokenRevoke, "m", v))]);
        var store = new Store();
        var audit = new Recorder();
        var replay = new SecurityJournalReplay(file, [NoSecurityReplay.Instance, store], Options.Create(new RedisOptions()), TimeProvider.System, audit, NullLogger<SecurityJournalReplay>.Instance);
        return (replay, store, audit);
    }

    [Theory]
    [InlineData(new[] { "same" }, 0, 0, 0, null)]
    [InlineData(new[] { "applied", "same" }, 1, 0, 0, "succeeded")]
    [InlineData(new[] { "applied", "held" }, 1, 1, 0, "held_back")]
    [InlineData(new[] { "damaged", "applied" }, 1, 0, 1, "failed")]
    public async Task The_Replay_Counts_What_It_Did_And_Audits_It(string[] values, int applied, int held, int failed, string? outcome)
    {
        var (replay, store, audit) = Make(values);

        var result = await replay.ReplayAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new ReplayResult(applied, held, failed), result);
        Assert.Equal(values, store.Seen);
        Assert.Equal(outcome, audit.Events.SingleOrDefault()?.Outcome);
    }

    [Theory]
    [InlineData("away")]
    [InlineData("wrapped")]
    public async Task A_Redis_That_Is_Away_Stops_The_Replay_So_It_Runs_Again(string value)
    {
        var (replay, store, _) = Make(value, "applied");

        _ = await Assert.ThrowsAsync<SharedStateUnavailableException>(() => replay.ReplayAsync(TestContext.Current.CancellationToken));

        Assert.Equal([value], store.Seen);
    }

    [Fact]
    public async Task A_Record_No_Store_Covers_Is_Left_Out()
    {
        var file = new SecurityJournalFile(directory, TimeProvider.System);
        file.Append([new SecurityRecord(SecurityOps.SessionEnd, "m", "one")]);
        var replay = new SecurityJournalReplay(file, [NoSecurityReplay.Instance], Options.Create(new RedisOptions()), TimeProvider.System, new Recorder(), NullLogger<SecurityJournalReplay>.Instance);

        Assert.Equal(new ReplayResult(0, 0, 0), await replay.ReplayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(ReplayOutcome.Unchanged, await NoSecurityReplay.Instance.ReplayAsync(new SecurityRecord(SecurityOps.SessionEnd, "m", "one"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void The_State_Of_The_Primary_Remembers_A_Replica_And_The_Last_Id()
    {
        var primary = new RedisPrimaryState();
        primary.Observe("first", 0);
        Assert.False(primary.SeenReplica);

        primary.Observe(null, 1);
        primary.Observe("second", 0);

        Assert.True(primary.SeenReplica);
        Assert.Equal("second", primary.RunId);
        Assert.Equal("abc", RedisPrimaryState.Field("# Server\r\nrun_id:abc\r\n", "run_id:"));
        Assert.Null(RedisPrimaryState.Field(null, "run_id:"));
    }

    [Fact]
    public async Task Without_A_Replica_There_Is_Nothing_To_Wait_For()
    {
        var options = Options.Create(new RedisOptions { ConnectionString = "127.0.0.1:1" });
        await using var barrier = new RedisReplicaBarrier(options, new RedisPrimaryState());

        Assert.Equal(0, barrier.Required);
        Assert.Equal(Confirmation.NotRequired, await barrier.ConfirmAsync(null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_Redis_That_Cannot_Be_Asked_Leaves_The_Write_Unconfirmed()
    {
        var options = Options.Create(new RedisOptions { ConnectionString = "127.0.0.1:1,connectTimeout=200,connectRetry=1,abortConnect=true", SecurityWriteReplicas = 1 });
        var barrier = new RedisReplicaBarrier(options, new RedisPrimaryState());

        Assert.Equal(Confirmation.Failed, await barrier.ConfirmAsync(null, TestContext.Current.CancellationToken));
        Assert.Equal(Confirmation.Failed, await barrier.ConfirmAsync(null, TestContext.Current.CancellationToken));
    }
}
