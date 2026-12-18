using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>Postponed mail and reminders against a real Dovecot (VIN-221): everything is kept in a folder and keywords on the server.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class SnoozeIntegrationTests(DovecotFixture dovecot)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

        var snoozed = await session.SnoozeMessagesAsync([message.Id], Now.AddHours(3), Token);

        Assert.Equal([message.Id], snoozed);
        Assert.Empty(await ListAsync(session, "INBOX"));
        var waiting = (await ListAsync(session, SnoozeNames.Folder)).Single();
        Assert.Equal("Later please", waiting.Subject);
        Assert.Empty(waiting.Labels); // the keyword with the time is not a label

        var early = await session.WakeDueAsync(account.Address, null, Now.AddHours(1), Token);
        Assert.Equal(new WakeResult(0, 0), early);
        Assert.Empty(await ListAsync(session, "INBOX"));

        var late = await session.WakeDueAsync(account.Address, null, Now.AddHours(4), Token);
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
            await first.SnoozeMessagesAsync([(await ListAsync(first, "INBOX")).Single().Id], Now.AddHours(1), Token);
        }

        await using var second = await OpenAsync(account);
        var woken = await second.WakeDueAsync(account.Address, null, Now.AddHours(2), Token);

        Assert.Equal(1, woken.Woken);
        Assert.Equal("Survives", (await ListAsync(second, "INBOX")).Single().Subject);
    }

    [Fact]
    public async Task Waking_Twice_Brings_Nothing_Twice()
    {
        var account = await AccountAsync("s2");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("a@vinette.test", account.Address, "three@vinette.test", "Once", "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await using var session = await OpenAsync(account);
        await session.SnoozeMessagesAsync([(await ListAsync(session, "INBOX")).Single().Id], Now.AddHours(1), Token);

        var first = await session.WakeDueAsync(account.Address, null, Now.AddHours(2), Token);
        var second = await session.WakeDueAsync(account.Address, null, Now.AddHours(2), Token);

        Assert.Equal(1, first.Woken);
        Assert.Equal(0, second.Woken);
        Assert.Single(await ListAsync(session, "INBOX"));
    }

    [Fact]
    public async Task Mail_Is_Not_Woken_When_Nothing_Was_Ever_Postponed()
    {
        var account = await AccountAsync("s3");
        await using var session = await OpenAsync(account);

        Assert.Equal(new WakeResult(0, 0), await session.WakeDueAsync(account.Address, null, Now, Token));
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
        await session.SetReminderAsync(sent.Id, Now.AddDays(3), Token);
        return (session, account, sent);
    }

    [Fact]
    public async Task An_Unanswered_Sent_Message_Comes_Back_To_The_Inbox_As_A_Flagged_Unread_Reminder_Once()
    {
        var (session, account, _) = await SentAsync("ra", answered: false);
        await using var _ = session;

        Assert.Equal(new WakeResult(0, 0), await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(1), Token));
        Assert.Empty(await ListAsync(session, "INBOX"));

        var due = await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(4), Token);
        var again = await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(5), Token);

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

        var due = await session.WakeDueAsync(account.Address, "Sent3", Now.AddDays(4), Token);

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
    [InlineData("$VinetteWake-abc")]
    [InlineData("$VinetteWake--5")]
    [InlineData("$VinetteWake-0")]
    [InlineData("$VinetteWake-99999999999999")]
    [InlineData("Work")]
    public void Anything_Else_Is_Not_A_Time(string keyword) =>
        Assert.Null(SnoozeNames.TimeOf(keyword, SnoozeNames.WakePrefix));
}
