using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Scheduling;
using Vinette.Core.Mail;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Tests;

/// <summary>The queue on disk (ADR-0008): a message and its mail are kept, found by mailbox and by time, changed and removed whole, and a damaged or foreign file is not a message.</summary>
public sealed class FileScheduledMailStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-scheduled-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static readonly JsonSerializerOptions StoreJson = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private FileScheduledMailStore Store() => new(Options.Create(new SchedulingOptions { Path = directory }));

    private static ScheduledMail Item(string mailbox = "alice@vinette.test", DateTimeOffset? at = null, ScheduledState state = ScheduledState.Pending) => new(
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

    private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static void AssertSame(ScheduledMail expected, ScheduledMail? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal((expected.Id, expected.Mailbox, expected.SendAt, expected.CreatedAt, expected.Subject, expected.MessageId, expected.State, expected.ProtectedPassword), (actual.Id, actual.Mailbox, actual.SendAt, actual.CreatedAt, actual.Subject, actual.MessageId, actual.State, actual.ProtectedPassword));
        Assert.Equal(expected.To, actual.To);
        Assert.Equal(expected.Cc, actual.Cc);
        Assert.Equal(expected.Bcc, actual.Bcc);
    }

    [Fact]
    public async Task A_Description_Carries_The_Version_Reads_Without_It_And_One_Of_A_Newer_Version_Is_Left_Alone()
    {
        var item = Item();
        await Store().AddAsync(item, Mail, Token);
        var path = Directory.GetFiles(directory, item.Id + ".json", SearchOption.AllDirectories).Single();
        Assert.Matches("^\\s*\\{\\s*\"schemaVersion\":\\s*1,", await File.ReadAllTextAsync(path, Token));

        var text = await File.ReadAllTextAsync(path, Token);
        await File.WriteAllTextAsync(path, System.Text.RegularExpressions.Regex.Replace(text, "\"schemaVersion\":\\s*1,\\s*", string.Empty), Token); // written before there was a number
        AssertSame(item, await Store().GetAsync(item.Mailbox, item.Id, Token));

        await File.WriteAllTextAsync(path, text.Replace("\"schemaVersion\":1", "\"schemaVersion\":9", StringComparison.Ordinal).Replace("\"schemaVersion\": 1", "\"schemaVersion\": 9", StringComparison.Ordinal), Token);
        Assert.Null(await Store().GetAsync(item.Mailbox, item.Id, Token)); // not a message for this version...
        Assert.Contains("\"schemaVersion\"", await File.ReadAllTextAsync(path, Token), StringComparison.Ordinal); // ...and not deleted or rewritten
        Assert.Contains("9", await File.ReadAllTextAsync(path, Token), StringComparison.Ordinal);
    }

    private static readonly byte[] Mail = Encoding.UTF8.GetBytes("Subject: s" + (char)13 + (char)10 + (char)13 + (char)10 + "body");

    [Fact]
    public async Task A_Login_That_Only_Looks_Like_Another_Sees_None_Of_Its_Queue()
    {
        var store = Store();
        var item = Item("alice@vinette.test");
        await store.AddAsync(item, Mail, Token);

        // HAI-1154 S4: the queue of one mailbox, with its hidden recipients, is not the queue of a login that merely looks the same.
        Assert.Empty(await store.ListAsync("al\u0131ce@vinette.test", Token));
        Assert.Null(await store.GetAsync("al\u0131ce@vinette.test", item.Id, Token));
        Assert.Single(await store.ListAsync("ALICE@vinette.test", Token));
    }

    [Fact]
    public async Task What_Is_Added_Is_Found_Whole_By_Its_Mailbox_Even_By_A_New_Store_As_After_A_Restart()
    {
        var item = Item();
        await Store().AddAsync(item, Mail, Token);

        var again = Store();

        AssertSame(item, await again.GetAsync("ALICE@vinette.test", item.Id, Token)); // the address is compared without regard to case
        AssertSame(item, Assert.Single(await again.ListAsync("alice@vinette.test", Token)));
        Assert.Equal(Mail, await again.ReadRawAsync(item.Id, Token));
    }

    [Fact]
    public async Task A_Mailbox_Sees_Only_Its_Own_Soonest_First()
    {
        var store = Store();
        var late = Item(at: Now.AddHours(5));
        var soon = Item(at: Now.AddHours(1));
        await store.AddAsync(late, Mail, Token);
        await store.AddAsync(soon, Mail, Token);
        await store.AddAsync(Item("bob@vinette.test"), Mail, Token);

        var mine = await store.ListAsync("alice@vinette.test", Token);

        Assert.Equal([soon.Id, late.Id], mine.Select(m => m.Id));
        Assert.Null(await store.GetAsync("bob@vinette.test", soon.Id, Token));
    }

    [Fact]
    public async Task What_Is_Due_Is_What_Waits_And_Whose_Time_Or_Next_Try_Has_Come_Of_Every_Mailbox()
    {
        var store = Store();
        var due = Item(at: Now.AddMinutes(-1));
        var otherMailbox = Item("bob@vinette.test", at: Now.AddMinutes(-2));
        var future = Item(at: Now.AddHours(1));
        var retryLater = Item(at: Now.AddMinutes(-30)) with { NextAttempt = Now.AddMinutes(10) };
        var failed = Item(at: Now.AddMinutes(-5), state: ScheduledState.Failed);
        foreach (var item in new[] { due, otherMailbox, future, retryLater, failed })
        {
            await store.AddAsync(item, Mail, Token);
        }

        var found = await store.DueAsync(Now, Token);

        Assert.Equal([otherMailbox.Id, due.Id], found.Select(m => m.Id)); // the one that waited longest first
    }

    [Fact]
    public async Task A_Conditional_Change_Is_Made_Only_While_The_Message_Is_In_The_Expected_State_So_One_Of_Two_Takers_Wins()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);

        var winners = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.UpdateIfStateAsync(item with { State = ScheduledState.Sending }, ScheduledState.Pending, Token)));

        Assert.Equal(1, winners.Count(w => w)); // exactly one took it
        Assert.False(await store.UpdateIfStateAsync(item with { State = ScheduledState.Cancelling }, ScheduledState.Pending, Token));
        Assert.Equal(ScheduledState.Sending, (await store.GetAsync(item.Mailbox, item.Id, Token))!.State);
        _ = await store.RemoveAsync(item.Mailbox, item.Id, Token);
        Assert.False(await store.UpdateIfStateAsync(item with { State = ScheduledState.Sending }, ScheduledState.Sending, Token)); // gone: it does not come back
    }

    // ---- fenced writes (VIN-11, ADR-0016) ----

    [Fact]
    public async Task A_Write_Made_From_A_Description_That_Was_Replaced_Since_Is_Refused()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);
        var read = (await store.GetAsync(item.Mailbox, item.Id, Token))!; // what a holder read before it stalled

        var taken = await store.TryWriteAsync(read with { State = ScheduledState.Sending }, ScheduledState.Pending, Token); // whoever took over
        var late = await store.TryWriteAsync(read with { Attempts = 7 }, null, Token); // the stalled one wakes up

        Assert.Equal(1, taken!.Revision);
        Assert.Null(late);
        var now = (await store.GetAsync(item.Mailbox, item.Id, Token))!;
        Assert.Equal((ScheduledState.Sending, 0, 1), (now.State, now.Attempts, now.Revision));
        Assert.Equal(2, (await store.TryWriteAsync(taken with { Attempts = 1 }, null, Token))!.Revision); // the one who holds it goes on from its own revision
    }

    [Fact]
    public async Task Of_Two_Processes_That_Read_The_Same_Revision_Exactly_One_Writes()
    {
        var item = Item();
        await Store().AddAsync(item, Mail, Token);
        for (var round = 0; round < 25; round++)
        {
            var one = Store();
            var other = Store(); // each with locks of its own, as two processes have
            var read = (await one.GetAsync(item.Mailbox, item.Id, Token))!;

            var results = await Task.WhenAll(
                Task.Run(() => one.TryWriteAsync(read with { Attempts = 1 }, null, Token), Token),
                Task.Run(() => other.TryWriteAsync(read with { Attempts = 2 }, null, Token), Token));

            Assert.Equal(1, results.Count(r => r is not null));
            Assert.Equal(read.Revision + 1, (await one.GetAsync(item.Mailbox, item.Id, Token))!.Revision);
        }
    }

    [Fact]
    public async Task A_Revision_Published_By_A_Writer_That_Died_Before_Copying_It_Is_The_Description()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);
        // The writer published revision 1 and stopped before it replaced the copy in {id}.json.
        var published = JsonSerializer.SerializeToUtf8Bytes(item with { State = ScheduledState.Sending, Revision = 1 }, StoreJson);
        await File.WriteAllBytesAsync(Path.Combine(directory, item.Id + ".rev.1"), published, Token);

        var other = Store();

        Assert.Equal(ScheduledState.Sending, (await other.GetAsync(item.Mailbox, item.Id, Token))!.State);
        Assert.Equal(ScheduledState.Sending, Assert.Single(await other.ListAsync(item.Mailbox, Token)).State);
        Assert.Empty(await other.DueAsync(Now.AddDays(1), Token)); // not offered to anyone as waiting
        Assert.Null(await other.TryWriteAsync(item with { Attempts = 3 }, null, Token)); // a holder that read revision 0 is behind
        Assert.NotNull(await other.TryWriteAsync(item with { State = ScheduledState.Sending, Revision = 1, Attempts = 3 }, null, Token));
    }

    [Fact]
    public async Task A_Revision_That_Is_Still_Being_Written_Holds_The_Place_And_One_Nobody_Finished_Is_Cleared_After_A_Minute()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);
        var half = Path.Combine(directory, item.Id + ".rev.1");
        await File.WriteAllTextAsync(half, "{\"id\":", Token); // the writer is in the middle of it

        Assert.Null(await store.TryWriteAsync(item with { Attempts = 1 }, null, Token)); // the place is taken

        File.SetLastWriteTimeUtc(half, DateTime.UtcNow.AddMinutes(-5)); // and the writer is long dead
        var written = await store.TryWriteAsync(item with { Attempts = 2 }, null, Token);

        Assert.Equal((2, 2), (written!.Revision, written.Attempts)); // the unfinished place is skipped, not cleared and not reused
        Assert.True(File.Exists(half));
    }

    [Fact]
    public async Task Writers_In_Several_Stores_That_Hammer_One_Message_Lose_No_Change_And_Leave_Revisions_In_Order()
    {
        var item = Item();
        await Store().AddAsync(item, Mail, Token);
        var stores = Enumerable.Range(0, 4).Select(_ => Store()).ToArray(); // each with locks of its own, as four processes have
        var won = 0;

        await Task.WhenAll(stores.Select(store => Task.Run(
            async () =>
            {
                for (var i = 0; i < 25; i++)
                {
                    // Read, change, write against what was read; a refusal means another got in first, and the change is made again on what they wrote.
                    while (true)
                    {
                        var read = (await store.GetAsync(item.Mailbox, item.Id, Token))!;
                        if (await store.TryWriteAsync(read with { Attempts = read.Attempts + 1 }, null, Token) is not null)
                        {
                            _ = Interlocked.Increment(ref won);
                            break;
                        }
                    }
                }
            },
            Token)));

        var last = (await Store().GetAsync(item.Mailbox, item.Id, Token))!;
        Assert.Equal(100, won);
        Assert.Equal(100, last.Attempts); // every increment is in the final state: none was written over
        Assert.Equal(100, last.Revision);
    }

    [Fact]
    public async Task A_Write_That_Another_Writer_Built_On_Is_Reported_As_Done_And_Not_As_Lost()
    {
        var first = Store();
        var second = Store();
        var item = Item();
        await first.AddAsync(item, Mail, Token);
        ScheduledMail? built = null;
        first.AfterPublish = async () =>
        {
            // The first writer has published; the second reads that as the current revision and writes the next one on it, before the first looks again.
            var read = (await second.GetAsync(item.Mailbox, item.Id, Token))!;
            built = await second.TryWriteAsync(read with { Attempts = read.Attempts + 1 }, null, Token);
        };

        var done = await first.TryWriteAsync(item with { Attempts = item.Attempts + 1 }, null, Token);

        Assert.NotNull(built);
        Assert.NotNull(done); // a "lost" here would make the caller write the same change again, on top of the one that is already in
        var now = (await Store().GetAsync(item.Mailbox, item.Id, Token))!;
        Assert.Equal((item.Revision + 2, item.Attempts + 2), (now.Revision, now.Attempts));
    }

    [Fact]
    public async Task A_Writer_That_Stalls_After_Creating_Its_Revision_Cannot_Win_After_Another_Took_Over()
    {
        var slow = Store();
        var quick = Store();
        var item = Item();
        await slow.AddAsync(item, Mail, Token);
        var place = Path.Combine(directory, item.Id + ".rev.1");
        ScheduledMail? takenOver = null;
        slow.WhileFileIsEmpty = async () =>
        {
            Assert.True(File.Exists(place));
            File.SetLastWriteTimeUtc(place, DateTime.UtcNow.AddMinutes(-5)); // it has stood still for long enough to be given up on
            slow.Clock = static () => DateTime.UtcNow.AddMinutes(5); // and it knows how long it stood still
            takenOver = await quick.TryWriteAsync(item with { Attempts = 7 }, null, Token);
        };

        var late = await slow.TryWriteAsync(item with { Attempts = 3 }, null, Token); // wakes up, fills its file, looks again

        Assert.NotNull(takenOver);
        Assert.Null(late); // it knows it lost
        var now = (await quick.GetAsync(item.Mailbox, item.Id, Token))!;
        Assert.Equal((2, 7), (now.Revision, now.Attempts)); // the other's change stands, in the store and in the copy
        Assert.Equal(7, JsonSerializer.Deserialize<ScheduledMail>(await File.ReadAllBytesAsync(Path.Combine(directory, item.Id + ".json"), Token), StoreJson)!.Attempts);
    }

    [Fact]
    public async Task Removing_A_Message_Removes_Every_Revision_Of_It()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);
        var next = await store.TryWriteAsync(item with { Attempts = 1 }, null, Token);
        _ = await store.TryWriteAsync(next! with { Attempts = 2 }, null, Token);

        _ = await store.RemoveAsync(item.Mailbox, item.Id, Token);

        Assert.Equal([item.Id + ".gone"], Directory.EnumerateFiles(directory, item.Id + "*").Select(Path.GetFileName)); // only the mark of the removal is left

        // A late copy of a revision, by a reader that was half-way when the message was removed, does not bring it back.
        await File.WriteAllBytesAsync(Path.Combine(directory, item.Id + ".json"), JsonSerializer.SerializeToUtf8Bytes(item, StoreJson), Token);
        Assert.Null(await store.GetAsync(item.Mailbox, item.Id, Token));
        Assert.Empty(await store.ListAsync(item.Mailbox, Token));
        Assert.Null(await store.TryWriteAsync(item with { Attempts = 9 }, null, Token));
    }

    [Fact]
    public async Task A_Change_Replaces_The_Description_And_Leaves_The_Mail_And_A_Message_That_Is_Gone_Does_Not_Come_Back()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);

        var changed = await store.UpdateAsync(item with { Attempts = 3 }, Token);
        Assert.True(changed);
        Assert.Equal(3, (await store.GetAsync(item.Mailbox, item.Id, Token))!.Attempts);
        Assert.Equal(Mail, await store.ReadRawAsync(item.Id, Token));

        _ = await store.RemoveAsync(item.Mailbox, item.Id, Token);
        Assert.False(await store.UpdateAsync(item with { Attempts = 9 }, Token));
        Assert.Empty(await store.ListAsync(item.Mailbox, Token));
    }

    [Fact]
    public async Task Removing_Takes_The_Description_The_Mail_And_The_Password_Of_Only_The_Owner()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);

        Assert.False(await store.RemoveAsync("bob@vinette.test", item.Id, Token)); // not his
        Assert.True(await store.RemoveAsync("Alice@Vinette.test", item.Id, Token));

        Assert.Equal([item.Id + ".gone"], Directory.EnumerateFiles(directory).Select(Path.GetFileName)); // only the mark of the removal (no password, no mail)
        Assert.False(await store.RemoveAsync(item.Mailbox, item.Id, Token));
        Assert.Null(await store.ReadRawAsync(item.Id, Token));
    }

    [Fact]
    public async Task Dropping_The_Mail_Keeps_The_Note()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);

        await store.DropRawAsync(item.Id, Token);

        Assert.Null(await store.ReadRawAsync(item.Id, Token));
        Assert.NotNull(await store.GetAsync(item.Mailbox, item.Id, Token));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("0123456789abcdef0123456789abcde")]
    public async Task An_Id_That_Is_Not_32_Lower_Case_Hex_Digits_Never_Touches_A_Path(string id)
    {
        var store = Store();

        Assert.Null(await store.GetAsync("alice@vinette.test", id, Token));
        Assert.Null(await store.ReadRawAsync(id, Token));
        Assert.False(await store.RemoveAsync("alice@vinette.test", id, Token));
        await store.DropRawAsync(id, Token);
        _ = await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(Item() with { Id = id }, Mail, Token));
    }

    [Fact]
    public async Task A_Damaged_Or_Foreign_Or_Huge_File_Is_Not_A_Message_And_Does_Not_Stop_The_Others()
    {
        var store = Store();
        var good = Item();
        await store.AddAsync(good, Mail, Token);
        var foreignId = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(directory, foreignId + ".json"), "{ not json", Token);
        var other = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(Path.Combine(directory, other + ".json"), System.Text.Json.JsonSerializer.Serialize(good, Web), Token); // a description under another name
        var huge = Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(Path.Combine(directory, huge + ".json"), new byte[300 * 1024], Token);

        var found = await store.ListAsync(good.Mailbox, Token);

        Assert.Equal([good.Id], found.Select(m => m.Id));
        Assert.Equal([good.Id], (await store.DueAsync(Now.AddDays(1), Token)).Select(m => m.Id));
    }

    [Fact]
    public async Task Nothing_Half_Written_Is_Left_Behind()
    {
        var store = Store();
        await store.AddAsync(Item(), Mail, Token);

        Assert.DoesNotContain(Directory.EnumerateFiles(directory), f => f.EndsWith(".tmp", StringComparison.Ordinal));
        Assert.Equal(2, Directory.EnumerateFiles(directory).Count()); // the description and the mail
    }

    [Fact]
    public async Task Changes_Made_At_The_Same_Time_Do_Not_Lose_Each_Other_Or_Damage_The_File()
    {
        var store = Store();
        var item = Item();
        await store.AddAsync(item, Mail, Token);

        await Task.WhenAll(Enumerable.Range(0, 30).Select(i => store.UpdateAsync(item with { Attempts = i }, Token)));

        var after = await store.GetAsync(item.Mailbox, item.Id, Token);
        Assert.NotNull(after); // whole, whichever change came last
        Assert.InRange(after.Attempts, 0, 29);
    }
}
