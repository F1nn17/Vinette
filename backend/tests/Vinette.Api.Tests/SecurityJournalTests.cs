using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Api.TwoFactor;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.Tests;

/// <summary>VIN-341: the journal of narrowed access on the volume, what counts as narrowing for the second step, and what an unconfirmed write says.</summary>
public sealed class SecurityJournalTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-journal-" + Guid.NewGuid().ToString("N"));
    private readonly Clock clock = new();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private SecurityJournalFile NewFile() => new(directory, clock);

    private static SecurityRecord Revoke(string id) => new(SecurityOps.TokenRevoke, "mailboxhash", id);

    [Fact]
    public void What_One_Instance_Appends_Another_Reads_In_Order()
    {
        var first = NewFile();
        first.Append([Revoke("one")]);
        clock.Now = clock.Now.AddSeconds(1);
        var second = NewFile();
        second.Append([Revoke("two"), Revoke("three")]);

        var read = NewFile().Read(clock.Now.AddHours(-1));

        Assert.Equal(["one", "two", "three"], read.Select(r => r.Value));
        Assert.Equal(2, Directory.GetFiles(directory).Length); // each instance writes a file of its own: appends on a shared volume cannot mix
    }

    [Fact]
    public void Records_Older_Than_The_Window_Are_Not_Read_And_Their_Files_Are_Removed()
    {
        NewFile().Append([Revoke("old")]);
        clock.Now = clock.Now.AddHours(30);
        var file = NewFile();
        file.Append([Revoke("new")]);

        Assert.Equal(["new"], file.Read(clock.Now.AddHours(-24)).Select(r => r.Value));
        file.Prune(clock.Now.AddHours(-24));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public void A_Line_Cut_Short_By_A_Crash_Is_Skipped()
    {
        var file = NewFile();
        file.Append([Revoke("whole")]);
        File.AppendAllText(Directory.GetFiles(directory).Single(), "{\"op\":\"token.rev");

        Assert.Equal(["whole"], file.Read(clock.Now.AddHours(-1)).Select(r => r.Value));
    }

    private static TwoFactorRecord Factors(string? totp, string[]? passkeys = null, string[]? codes = null) => TwoFactorRecord.Empty with
    {
        ProtectedTotpSecret = totp,
        Passkeys = [.. (passkeys ?? []).Select(id => new StoredPasskey(id, "name " + id, "key", 0, DateTimeOffset.UnixEpoch, null))],
        RecoveryCodeHashes = codes ?? [],
    };

    private static TwoFactorRecord Replay(TwoFactorRecord state, IEnumerable<SecurityRecord> records) =>
        records.Aggregate(state, (current, record) => SecondFactorNarrowing.Apply(current, record).Record);

    [Fact]
    public void The_Journal_Holds_Digests_Only()
    {
        var secret = Guid.NewGuid().ToString("N");
        var code = Guid.NewGuid().ToString("N");
        var change = SecondFactorNarrowing.Diff("mailboxhash", Factors(secret, ["credential-a"], [code]), Factors(null, ["credential-a"]));
        var file = NewFile();
        file.Append(change.Narrowed);

        var text = File.ReadAllText(Directory.GetFiles(directory).Single());

        Assert.Equal(2, change.Narrowed.Count);
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(code, text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Spent_Code_Is_Spent_Again_And_Twice_Is_The_Same_As_Once()
    {
        var before = Factors("secret", codes: ["a", "b"]);
        var records = SecondFactorNarrowing.Diff("m", before, Factors("secret", codes: ["b"])).Narrowed;

        var once = Replay(before, records);

        Assert.Equal(["b"], once.RecoveryCodeHashes);
        Assert.Same(once, Replay(once, records));
    }

    [Fact]
    public void A_Replay_Does_Not_Undo_A_Later_Enrolment()
    {
        var records = SecondFactorNarrowing.Diff("m", Factors("old", ["a"]), Factors(null, ["a"])).Narrowed; // the authenticator was turned off
        var again = Factors("new", ["a"]); // and set up again

        Assert.Same(again, Replay(again, records));
    }

    [Fact]
    public void A_Replay_Never_Takes_Away_The_Last_Second_Factor()
    {
        // The person replaced the authenticator; the failover kept the old one and lost the new one. Removing the old one would open the mailbox to the password alone.
        var old = Factors("old", codes: ["a"]);
        var records = SecondFactorNarrowing.Diff("m", old, Factors(null)).Narrowed;

        var after = Replay(old, records);

        Assert.Equal("old", after.ProtectedTotpSecret);
        Assert.Contains(records, r => SecondFactorNarrowing.Apply(old, r).HeldBack);
    }

    [Fact]
    public void A_Removed_Passkey_Stays_Removed_While_Another_Factor_Remains()
    {
        var before = Factors("secret", ["lost-phone"]);
        var records = SecondFactorNarrowing.Diff("m", before, Factors("secret")).Narrowed;

        Assert.Empty(Replay(before, records).Passkeys);
    }

    [Fact]
    public void A_Used_Authenticator_Period_Only_Moves_Forward()
    {
        var before = Factors("secret") with { TotpLastStep = 10 };
        var records = SecondFactorNarrowing.Diff("m", before, before with { TotpLastStep = 12 }).Narrowed;

        Assert.Equal(12, Replay(before, records).TotpLastStep);
        Assert.Equal(20, Replay(before with { TotpLastStep = 20 }, records).TotpLastStep);
    }

    [Fact]
    public void A_New_Factor_Asks_For_Confirmation_And_A_Passkey_Use_Does_Not()
    {
        Assert.True(SecondFactorNarrowing.Diff("m", TwoFactorRecord.Empty, Factors("secret", codes: ["a"])).Strengthened);
        var before = Factors(null, ["a"]);
        var used = before with { Passkeys = [before.Passkeys[0] with { SignCount = 4 }] };
        var change = SecondFactorNarrowing.Diff("m", before, used);
        Assert.False(change.Strengthened);
        Assert.Empty(change.Narrowed);
    }

    private sealed class Barrier(Confirmation answer) : IReplicaBarrier
    {
        public Task<Confirmation> ConfirmAsync(string? primaryBefore, CancellationToken cancellationToken) => Task.FromResult(answer);
    }

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit) => Events.Add(audit);
    }

    [Theory]
    [InlineData(Confirmation.Confirmed, false)]
    [InlineData(Confirmation.NotRequired, false)]
    [InlineData(Confirmation.TimedOut, true)]
    [InlineData(Confirmation.PrimaryChanged, true)]
    [InlineData(Confirmation.Failed, true)]
    public async Task An_Unconfirmed_Write_Is_Journalled_And_Said_In_The_Answer_And_The_Audit(Confirmation answer, bool unconfirmed)
    {
        var audit = new Recorder();
        var http = new DefaultHttpContext();
        var file = NewFile();
        var journal = new SecurityJournal(file, new Barrier(answer), new RedisPrimaryState(), audit, new HttpContextAccessor { HttpContext = http }, NullLogger<SecurityJournal>.Instance);

        await journal.WrittenAsync("token", null, [Revoke("one")]);

        Assert.Single(file.Read(clock.Now.AddHours(-1)));
        Assert.Equal(unconfirmed ? "unconfirmed" : string.Empty, http.Response.Headers[SecurityJournal.ResponseHeader].ToString());
        Assert.Equal(unconfirmed, audit.Events.Any(e => e is { Type: "security.write", Outcome: "unconfirmed" }));
    }

    [Theory]
    [InlineData("SecurityWriteReplicas", "-1")]
    [InlineData("SecurityWriteTimeout", "00:00:10")]
    [InlineData("SecurityWriteTimeout", "00:00:00")]
    [InlineData("SecurityJournalRetention", "00:00:01")]
    public void A_Setting_Out_Of_Range_Stops_The_Start(string name, string value)
    {
        var options = new RedisOptions();
        var property = typeof(RedisOptions).GetProperty(name)!;
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        property.SetValue(options, type == typeof(TimeSpan) ? TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));

        Assert.True(new RedisOptionsValidator(Options.Create(new SessionLifetimeOptions())).Validate(null, options).Failed);
    }
}
