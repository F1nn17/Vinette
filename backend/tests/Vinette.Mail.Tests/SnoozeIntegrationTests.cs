using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>
/// Postponed mail and reminders against a real Dovecot (VIN-221, VNT-22): what is postponed lives in a folder with one fixed keyword on the server, the time
/// it comes back is kept apart (here in memory; in the application in the user's settings), so no keyword is made for each time.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class SnoozeIntegrationTests(DovecotFixture dovecot)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly MemorySchedule schedule = new();

    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);

    private static string Mail(string from, string to, string id, string subject, string date, string? references = null) =>
        $"From: {from}\r\nTo: {to}\r\nSubject: {subject}\r\nDate: {date}\r\nMessage-ID: <{id}>\r\n"
        + (references is null ? string.Empty : $"In-Reply-To: <{references}>\r\nReferences: <{references}>\r\n")
        + "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nbody\r\n";

    private async Task<IMailSession> OpenAsync(MailAccount account)
    {
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        return await factory.OpenAsync(new MailCredentials("s", account.Address, account.Password), Token);
    }

    private async Task<MailAccount> AccountAsync(string prefix) => await dovecot.CreateAccountAsync($"{prefix}{Guid.NewGuid():N}"[..14], Token);

    private static async Task<IReadOnlyList<MessageListItem>> ListAsync(IMailSession session, string folder) =>
        (await session.ListMessagesAsync(new MessageListQuery(folder, null, 50), Token)).Items;

    [Fact]
    public async Task A_Postponed_Message_Waits_In_The_Snoozed_Folder_And_Comes_Back_Unread_At_Its_Time()
    {
        var account = await AccountAsync("sn");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "one@vinette.test", "Later please", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        var message = (await ListAsync(session, "INBOX")).Single();
        await session.UpdateFlagsAsync(message.Id, new MessageFlagChange(true, null), Token); // it was read

        var snoozed = await session.SnoozeMessagesAsync([message.Id], Now.AddHours(3), schedule, Token);

        Assert.Equal([message.Id], snoozed);
        Assert.Empty(await ListAsync(session, "INBOX"));
        var waiting = (await ListAsync(session, SnoozeNames.Folder)).Single();
        Assert.Equal("Later please", waiting.Subject);
        Assert.Empty(waiting.Labels); // the keyword is not a label

        var early = await session.WakeDueAsync(account.Address, null, Now.AddHours(1), schedule, Token);
        Assert.Equal(new WakeResult(0, 0), early);
        Assert.Empty(await ListAsync(session, "INBOX"));

        var late = await session.WakeDueAsync(account.Address, null, Now.AddHours(4), schedule, Token);
        Assert.Equal(new WakeResult(1, 0), late);
        var back = (await ListAsync(session, "INBOX")).Single();
        Assert.Equal("Later please", back.Subject);
        Assert.False(back.Seen);
        Assert.Empty(back.Labels);
        Assert.Empty(await ListAsync(session, SnoozeNames.Folder));
    }

    [Fact]
    public async Task What_Is_Postponed_Is_Seen_By_A_New_Connection_As_After_A_Restart_Or_From_Another_Instance()
    {
        var account = await AccountAsync("sr");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "two@vinette.test", "Survives", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using (var first = await OpenAsync(account))
        {
            await first.SnoozeMessagesAsync([(await ListAsync(first, "INBOX")).Single().Id], Now.AddHours(1), schedule, Token);
        }

        await using var second = await OpenAsync(account);
        var woken = await second.WakeDueAsync(account.Address, null, Now.AddHours(2), schedule, Token);

        Assert.Equal(1, woken.Woken);
        Assert.Equal("Survives", (await ListAsync(second, "INBOX")).Single().Subject);
    }

    [Fact]
    public async Task Waking_Twice_Brings_Nothing_Twice()
    {
        var account = await AccountAsync("s2");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "three@vinette.test", "Once", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        await session.SnoozeMessagesAsync([(await ListAsync(session, "INBOX")).Single().Id], Now.AddHours(1), schedule, Token);

        var first = await session.WakeDueAsync(account.Address, null, Now.AddHours(2), schedule, Token);
        var second = await session.WakeDueAsync(account.Address, null, Now.AddHours(2), schedule, Token);

        Assert.Equal(1, first.Woken);
        Assert.Equal(0, second.Woken);
        Assert.Single(await ListAsync(session, "INBOX"));
    }

    [Fact]
    public async Task Mail_Is_Not_Woken_When_Nothing_Was_Ever_Postponed()
    {
        var account = await AccountAsync("s3");
        await using var session = await OpenAsync(account);

        Assert.Equal(new WakeResult(0, 0), await session.WakeDueAsync(account.Address, null, Now, schedule, Token));
    }

    private sealed class MemorySchedule : ISnoozeSchedule
    {
        public List<SnoozeEntry> Entries { get; } = [];

        public Task<IReadOnlyList<SnoozeEntry>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SnoozeEntry>>([.. Entries]);

        public Task AddAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken)
        {
            Entries.RemoveAll(e => entries.Any(n => Same(e, n)));
            Entries.AddRange(entries);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken)
        {
            Entries.RemoveAll(e => entries.Any(n => Same(e, n)));
            return Task.CompletedTask;
        }

        private static bool Same(SnoozeEntry a, SnoozeEntry b) => a.Kind == b.Kind && a.Folder == b.Folder && a.MessageId == b.MessageId;
    }

    /// <summary>What the folder lists as keywords the client may set (the vocabulary of the folder), read through a connection of its own.</summary>
    private async Task<IReadOnlySet<string>> KeywordsOfAsync(MailAccount account, string folder)
    {
        using var client = new ImapClient();
        await client.ConnectAsync(dovecot.Host, dovecot.ImapPort, SecureSocketOptions.None, Token);
        await client.AuthenticateAsync(account.Address, account.Password, Token);
        var opened = await client.GetFolderAsync(folder, Token);
        await opened.OpenAsync(FolderAccess.ReadOnly, Token);
        return opened.PermanentKeywords.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Puts a keyword on every message of the folder, as an older version of the application did (the time in the name).</summary>
    private async Task KeywordAsync(MailAccount account, string folder, string keyword)
    {
        using var client = new ImapClient();
        await client.ConnectAsync(dovecot.Host, dovecot.ImapPort, SecureSocketOptions.None, Token);
        await client.AuthenticateAsync(account.Address, account.Password, Token);
        var opened = await client.GetFolderAsync(folder, Token);
        await opened.OpenAsync(FolderAccess.ReadWrite, Token);
        var all = await opened.SearchAsync(MailKit.Search.SearchQuery.All, Token);
        await opened.AddFlagsAsync(all, MessageFlags.None, new HashSet<string> { keyword }, silent: true, Token);
    }

    [Fact]
    public async Task Thirty_Messages_With_Different_Times_Come_Back_On_Time_Without_Thirty_New_Keywords()
    {
        var account = await AccountAsync("s30");
        await dovecot.CreateFolderAsync(account, SnoozeNames.Folder, Token);
        var before = await KeywordsOfAsync(account, "INBOX");
        for (var i = 0; i < 30; i++)
        {
            await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, $"m{i}@vinette.test", $"Message {i:D2}", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        }

        await using var session = await OpenAsync(account);
        var items = (await ListAsync(session, "INBOX")).OrderBy(i => i.Subject, StringComparer.Ordinal).ToList();
        for (var i = 0; i < 30; i++)
        {
            await session.SnoozeMessagesAsync([items[i].Id], Now.AddMinutes(10 * (i + 1)), schedule, Token); // thirty different times
        }

        Assert.Equal(30, schedule.Entries.Count);
        var inbox = await KeywordsOfAsync(account, "INBOX");
        var snoozed = await KeywordsOfAsync(account, SnoozeNames.Folder);
        Assert.DoesNotContain(inbox.Concat(snoozed), k => k.StartsWith(SnoozeNames.WakePrefix, StringComparison.OrdinalIgnoreCase));
        Assert.True(snoozed.Except(before, StringComparer.OrdinalIgnoreCase).Count() <= 1, "at most the one fixed keyword is new"); // not thirty

        // 45 minutes in: the first four (10, 20, 30 and 40 minutes) are due, the rest are not.
        var early = await session.WakeDueAsync(account.Address, null, Now.AddMinutes(45), schedule, Token);
        Assert.Equal(4, early.Woken);
        Assert.Equal(["Message 00", "Message 01", "Message 02", "Message 03"], (await ListAsync(session, "INBOX")).Select(i => i.Subject).Order(StringComparer.Ordinal));
        Assert.Equal(26, schedule.Entries.Count);

        var late = await session.WakeDueAsync(account.Address, null, Now.AddHours(6), schedule, Token);
        Assert.Equal(26, late.Woken);
        Assert.Equal(30, (await ListAsync(session, "INBOX")).Count);
        Assert.Empty(schedule.Entries);
    }

    [Fact]
    public async Task A_Message_With_The_Older_Keyword_With_Its_Time_In_The_Name_Still_Comes_Back()
    {
        var account = await AccountAsync("sl");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "old@vinette.test", "Old way", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        await session.SnoozeMessagesAsync([(await ListAsync(session, "INBOX")).Single().Id], Now.AddHours(5), schedule, Token);
        schedule.Entries.Clear(); // as if the message was postponed by a version that kept the time in the keyword
        await KeywordAsync(account, SnoozeNames.Folder, SnoozeNames.WakeKeyword(Now.AddHours(2)));

        var early = await session.WakeDueAsync(account.Address, null, Now.AddHours(1), schedule, Token);
        var due = await session.WakeDueAsync(account.Address, null, Now.AddHours(3), schedule, Token);

        Assert.Equal(0, early.Woken);
        Assert.Equal(1, due.Woken);
        var back = (await ListAsync(session, "INBOX")).Single();
        Assert.Equal("Old way", back.Subject);
        Assert.False(back.Seen);
        Assert.DoesNotContain(await KeywordsOfInboxMessageAsync(account), k => k.StartsWith("$VinetteWake", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<string>> KeywordsOfInboxMessageAsync(MailAccount account)
    {
        using var client = new ImapClient();
        await client.ConnectAsync(dovecot.Host, dovecot.ImapPort, SecureSocketOptions.None, Token);
        await client.AuthenticateAsync(account.Address, account.Password, Token);
        await client.Inbox.OpenAsync(FolderAccess.ReadOnly, Token);
        var found = await client.Inbox.FetchAsync(0, -1, MessageSummaryItems.Flags, Token);
        return [.. found.SelectMany(m => m.Keywords)];
    }

    [Fact]
    public async Task A_Message_With_A_Very_Long_Message_Id_Can_Be_Postponed_And_Comes_Back_On_Time()
    {
        var account = await AccountAsync("sx");
        var longId = new string('x', 480) + "@vinette.test"; // 493 characters: more than the settings keep a time under
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, longId, "Long id", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "short@vinette.test", "Short id", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        var both = (await ListAsync(session, "INBOX")).Select(i => i.Id).ToList();

        var snoozed = await session.SnoozeMessagesAsync(both, Now.AddHours(3), schedule, Token); // one batch: the long one must not drop the other

        Assert.Equal(2, snoozed.Count);
        Assert.Equal(["short@vinette.test"], schedule.Entries.Select(e => e.MessageId)); // the long one keeps its time in the keyword
        Assert.Equal(0, (await session.WakeDueAsync(account.Address, null, Now.AddHours(1), schedule, Token)).Woken);
        Assert.Equal(2, (await session.WakeDueAsync(account.Address, null, Now.AddHours(4), schedule, Token)).Woken);
        Assert.Equal(["Long id", "Short id"], (await ListAsync(session, "INBOX")).Select(i => i.Subject).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_Sent_Message_With_A_Very_Long_Message_Id_Can_Be_Awaited()
    {
        var account = await AccountAsync("sy");
        await dovecot.CreateFolderAsync(account, "Sent3", Token);
        var longId = new string('y', 480) + "@vinette.test";
        await dovecot.SaveRawMessageAsync(account, "Sent3", Mail(account.Address, "bob@vinette.test", longId, "Long question", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        var sent = (await ListAsync(session, "Sent3")).Single();

        await session.SetReminderAsync(sent.Id, Now.AddDays(3), schedule, Token);

        Assert.Empty(schedule.Entries);
        Assert.Equal(0, (await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(1), schedule, Token)).Reminded);
        Assert.Equal(1, (await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(4), schedule, Token)).Reminded);
        Assert.Equal("Long question", (await ListAsync(session, "INBOX")).Single().Subject);
    }

    [Fact]
    public async Task A_Message_That_Waits_Without_Any_Time_Is_Brought_Back_At_The_Next_Call_And_Not_Kept_Forever()
    {
        var account = await AccountAsync("so");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "lost@vinette.test", "Lost time", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        await session.SnoozeMessagesAsync([(await ListAsync(session, "INBOX")).Single().Id], Now.AddDays(300), schedule, Token);
        schedule.Entries.Clear(); // the time was lost (the document was removed, or the postponing was cut short)

        var result = await session.WakeDueAsync(account.Address, null, Now, schedule, Token);

        Assert.Equal(1, result.Woken);
        Assert.Equal("Lost time", (await ListAsync(session, "INBOX")).Single().Subject);
        Assert.Empty(await ListAsync(session, SnoozeNames.Folder));
    }

    [Fact]
    public async Task A_Message_Put_In_The_Folder_By_Hand_Without_The_Keyword_Is_Left_Alone()
    {
        var account = await AccountAsync("sh");
        await dovecot.CreateFolderAsync(account, SnoozeNames.Folder, Token);
        await dovecot.SaveRawMessageAsync(account, SnoozeNames.Folder, Mail("a@vinette.test", account.Address, "hand@vinette.test", "By hand", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);

        var result = await session.WakeDueAsync(account.Address, null, Now, schedule, Token);

        Assert.Equal(0, result.Woken);
        Assert.Single(await ListAsync(session, SnoozeNames.Folder));
    }

    [Fact]
    public async Task A_Time_Whose_Message_Is_Gone_Is_Forgotten_Once_It_Is_Due()
    {
        var account = await AccountAsync("sg");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "gone@vinette.test", "Taken out", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        var message = (await ListAsync(session, "INBOX")).Single();
        await session.SnoozeMessagesAsync([message.Id], Now.AddHours(1), schedule, Token);
        var waiting = (await ListAsync(session, SnoozeNames.Folder)).Single();
        await session.DeleteMessagePermanentlyAsync(waiting.Id, Token);

        await session.WakeDueAsync(account.Address, null, Now.AddHours(2), schedule, Token);

        Assert.Empty(schedule.Entries);
    }

    private async Task<(IMailSession Session, MailAccount Account, MessageListItem Sent)> SentAsync(string prefix, bool answered)
    {
        var account = await AccountAsync(prefix);
        await dovecot.CreateFolderAsync(account, "Sent3", Token);
        await dovecot.SaveRawMessageAsync(account, "Sent3", Mail(account.Address, "bob@vinette.test", $"{prefix}-q@vinette.test", "Question", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        if (answered)
        {
            await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("bob@vinette.test", account.Address, $"{prefix}-a@vinette.test", "Re: Question", "Tue, 02 Jun 2026 10:00:00 +0000", $"{prefix}-q@vinette.test"), Token);
        }

        var session = await OpenAsync(account);
        var sent = (await ListAsync(session, "Sent3")).Single();
        await session.SetReminderAsync(sent.Id, Now.AddDays(3), schedule, Token);
        return (session, account, sent);
    }

    [Fact]
    public async Task An_Unanswered_Sent_Message_Comes_Back_To_The_Inbox_As_A_Flagged_Unread_Reminder_Once()
    {
        var (session, account, _) = await SentAsync("ra", answered: false);
        await using var _ = session;

        Assert.Equal(new WakeResult(0, 0), await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(1), schedule, Token));
        Assert.Empty(await ListAsync(session, "INBOX"));

        var due = await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(4), schedule, Token);
        var again = await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(5), schedule, Token);

        Assert.Equal(new WakeResult(0, 1), due);
        Assert.Equal(new WakeResult(0, 0), again);
        var reminder = (await ListAsync(session, "INBOX")).Single();
        Assert.Equal("Question", reminder.Subject);
        Assert.True(reminder.Flagged);
        Assert.False(reminder.Seen);
        Assert.Empty(reminder.Labels);
        Assert.Single(await ListAsync(session, "Sent3")); // the sent message itself stays
    }

    [Fact]
    public async Task An_Answered_Sent_Message_Gives_No_Reminder_And_Loses_Its_Mark()
    {
        var (session, account, _) = await SentAsync("rb", answered: true);
        await using var _ = session;

        var due = await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(4), schedule, Token);

        Assert.Equal(new WakeResult(0, 0), due);
        Assert.Equal(["Re: Question"], (await ListAsync(session, "INBOX")).Select(i => i.Subject));
        Assert.Empty((await ListAsync(session, "Sent3")).Single().Labels);
    }
}

public sealed class SnoozeNamesTests
{
    [Fact]
    public void The_Time_Is_Read_Back_From_Its_Keyword()
    {
        var at = new DateTimeOffset(2026, 6, 10, 15, 30, 0, TimeSpan.Zero);

        Assert.Equal(at, SnoozeNames.TimeOf(SnoozeNames.WakeKeyword(at), SnoozeNames.WakePrefix));
        Assert.Equal(at, SnoozeNames.TimeOf(SnoozeNames.RemindKeyword(at), SnoozeNames.RemindPrefix));
    }

    [Theory]
    [InlineData("a@b")]
    public void A_Normal_Message_Id_Can_Have_Its_Time_Kept(string id) => Assert.True(SnoozeNames.CanKeepUnder(id));

    [Fact]
    public void A_Message_Id_That_Is_Missing_Too_Long_Or_Has_Control_Characters_Cannot()
    {
        Assert.False(SnoozeNames.CanKeepUnder(null));
        Assert.False(SnoozeNames.CanKeepUnder(string.Empty));
        Assert.True(SnoozeNames.CanKeepUnder(new string('a', SnoozeNames.MaxMessageIdLength)));
        Assert.False(SnoozeNames.CanKeepUnder(new string('a', SnoozeNames.MaxMessageIdLength + 1)));
        Assert.False(SnoozeNames.CanKeepUnder("a\r\nb@x"));
    }

    [Theory]
    [InlineData("$VinetteWake-abc")]
    [InlineData("$VinetteWake--5")]
    [InlineData("$VinetteWake-0")]
    [InlineData("$VinetteWake-99999999999999")]
    [InlineData("Work")]
    public void Anything_Else_Is_Not_A_Time(string keyword) =>
        Assert.Null(SnoozeNames.TimeOf(keyword, SnoozeNames.WakePrefix));
}
