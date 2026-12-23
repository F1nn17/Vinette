using Vinette.Api.Auth;
using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>VIN-338 with VIN-341: what the Redis store of trusted browsers journals as taken away, and how the replay takes it away again. Real Redis: <c>SecurityJournalRedisTests</c>.</summary>
public sealed class TrustedDeviceJournalTests
{
    private const string Alice = "alice@vinette.test";

    private static readonly DateTimeOffset Start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private readonly Memory documents = new();
    private readonly Recorder journal = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Memory : ITrustedDeviceDocuments
    {
        public Dictionary<string, RedisCasDocuments.Versioned> Stored { get; } = [];

        public bool LoseTheAnswer { get; set; }

        public int LoseTheRace { get; set; }

        public Task<RedisCasDocuments.Versioned> ReadAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult(Stored.TryGetValue(id, out var found) ? found : new RedisCasDocuments.Versioned(RedisCasDocuments.None, null));

        public Task<bool> TryWriteAsync(string id, long expectedVersion, byte[] bytes, CancellationToken cancellationToken)
        {
            if (LoseTheRace > 0)
            {
                LoseTheRace--;
                return Task.FromResult(false);
            }

            Stored[id] = new RedisCasDocuments.Versioned(expectedVersion + 1, bytes);
            return LoseTheAnswer ? Task.FromException<bool>(new SharedStateUnavailableException("lost", new TimeoutException())) : Task.FromResult(true);
        }
    }

    private sealed class Recorder : ISecurityJournal
    {
        public List<SecurityRecord> Records { get; } = [];

        public string? Primary => "run";

        public Task WrittenAsync(string kind, string? primaryBefore, IReadOnlyList<SecurityRecord> narrowed)
        {
            Records.AddRange(narrowed);
            return Task.CompletedTask;
        }
    }

    private static TrustedDevice Device(string hash) => new(hash, Start, Start.AddDays(180), 0);

    private async Task<RedisTrustedDeviceStore> StoreWithAsync(params string[] hashes)
    {
        var store = new RedisTrustedDeviceStore(documents, journal);
        await store.UpdateAsync(Alice, _ => [.. hashes.Select(Device)], Token);
        return store;
    }

    [Fact]
    public async Task Only_A_Browser_That_Stops_Being_Trusted_Is_Journalled()
    {
        var store = await StoreWithAsync("one", "two");
        await store.UpdateAsync(Alice, current => [.. current.Select(d => d with { Failures = d.Failures + 1 })], Token);
        Assert.Empty(journal.Records);

        documents.LoseTheRace = 1;
        await store.UpdateAsync(Alice, current => [.. current.Where(d => d.Hash != "one")], Token);

        var record = Assert.Single(journal.Records);
        Assert.Equal((SecurityOps.TrustedDeviceRemove, "one"), (record.Op, record.Value));
        Assert.DoesNotContain("@", record.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Change_That_Changes_Nothing_Is_Not_Written()
    {
        var store = await StoreWithAsync("one");
        var version = documents.Stored.Values.Single().Version;

        await store.UpdateAsync(Alice, current => [.. current], Token);

        Assert.Equal(version, documents.Stored.Values.Single().Version);
    }

    [Fact]
    public async Task A_Withdrawal_Whose_Answer_Was_Lost_Is_Journalled_All_The_Same()
    {
        var store = await StoreWithAsync("one");
        documents.LoseTheAnswer = true;

        await Assert.ThrowsAsync<SharedStateUnavailableException>(() => store.UpdateAsync(Alice, _ => [], Token));

        Assert.Equal("one", Assert.Single(journal.Records).Value);
    }

    [Fact]
    public async Task The_Replay_Takes_Away_The_Named_Browser_Only_And_Journals_Nothing()
    {
        var store = await StoreWithAsync("one", "two");
        var before = documents.Stored.Single();
        await store.UpdateAsync(Alice, current => [.. current.Where(d => d.Hash != "one")], Token);
        var record = Assert.Single(journal.Records);
        documents.Stored[before.Key] = before.Value; // a replica that was behind
        journal.Records.Clear();
        ISecurityReplay replay = store;

        Assert.True(replay.Covers(record.Op));
        Assert.False(replay.Covers(SecurityOps.TokenRevoke));
        Assert.Equal(ReplayOutcome.Applied, await replay.ReplayAsync(record, Token));
        Assert.Equal(ReplayOutcome.Unchanged, await replay.ReplayAsync(record, Token));
        Assert.Equal(ReplayOutcome.Unchanged, await replay.ReplayAsync(record with { Subject = "../x" }, Token));
        Assert.Equal(["two"], (await store.GetAsync(Alice, Token)).Select(d => d.Hash));
        Assert.Empty(journal.Records);
    }
}
