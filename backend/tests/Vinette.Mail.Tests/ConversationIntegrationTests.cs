using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>The conversation of a message against a real Dovecot (VIN-215): a chain whose messages lie in three folders.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class ConversationIntegrationTests(DovecotFixture dovecot)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Mail(string id, string subject, string? inReplyTo, string? references, string date) =>
        $"From: a@vinette.test\r\nTo: b@vinette.test\r\nSubject: {subject}\r\nDate: {date}\r\nMessage-ID: <{id}>\r\n"
        + (inReplyTo is null ? string.Empty : $"In-Reply-To: <{inReplyTo}>\r\n")
        + (references is null ? string.Empty : $"References: {references}\r\n")
        + "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nbody\r\n";

    private async Task<MailAccount> ChainAsync()
    {
        var account = await dovecot.CreateAccountAsync($"cv{Guid.NewGuid():N}"[..14], Token);
        await dovecot.CreateFolderAsync(account, "Archive2", Token);
        await dovecot.CreateFolderAsync(account, "Sent2", Token);
        // the first message is archived, the answer sits in "Sent2", the answer to the answer in the inbox, and one stranger beside them
        await dovecot.SaveRawMessageAsync(account, "Archive2", Mail("root1@vinette.test", "Plan", null, null, "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await dovecot.SaveRawMessageAsync(account, "Sent2", Mail("re1@vinette.test", "Re: Plan", "root1@vinette.test", "<root1@vinette.test>", "Mon, 01 Jun 2026 11:00:00 +0000"), Token);
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("re2@vinette.test", "Re: Re: Plan", "re1@vinette.test", "<root1@vinette.test> <re1@vinette.test>", "Mon, 01 Jun 2026 12:00:00 +0000"), Token);
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("other@vinette.test", "Something else", null, null, "Mon, 01 Jun 2026 13:00:00 +0000"), Token);
        return account;
    }

    private async Task<IMailSession> OpenAsync(MailAccount account)
    {
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        return await factory.OpenAsync(new MailCredentials("s", account.Address, account.Password), Token);
    }

    private static async Task<MessageListItem> FindAsync(IMailSession session, string folder, string subject)
    {
        var page = await session.ListMessagesAsync(new MessageListQuery(folder, null, 50), Token);
        return page.Items.Single(i => i.Subject == subject);
    }

    [Fact]
    public async Task Any_Message_Of_A_Chain_Finds_The_Whole_Chain_In_All_Folders_Oldest_First()
    {
        var account = await ChainAsync();
        await using var session = await OpenAsync(account);

        foreach (var (folder, subject) in new[] { ("Sent2", "Re: Plan"), ("INBOX", "Re: Re: Plan"), ("Archive2", "Plan") })
        {
            var open = await FindAsync(session, folder, subject);
            var thread = await session.GetConversationAsync(open.Id, Token);

            Assert.Equal(["Plan", "Re: Plan", "Re: Re: Plan"], thread.Items.Select(i => i.Subject));
            Assert.Equal(["Archive2", "Sent2", "INBOX"], thread.Items.Select(i => i.Id.Folder));
            Assert.Single(thread.Items.Select(i => i.ThreadKey).Distinct());
            Assert.False(thread.Truncated);
        }
    }

    [Fact]
    public async Task A_Message_That_Is_Linked_To_Nothing_Is_A_Conversation_Of_One()
    {
        var account = await ChainAsync();
        await using var session = await OpenAsync(account);

        var thread = await session.GetConversationAsync((await FindAsync(session, "INBOX", "Something else")).Id, Token);

        Assert.Equal(["Something else"], thread.Items.Select(i => i.Subject));
    }

    [Fact]
    public async Task The_List_Gives_Every_Message_Of_A_Chain_The_Same_Key_And_The_Stranger_Another()
    {
        var account = await ChainAsync();
        await using var session = await OpenAsync(account);

        var reply = await FindAsync(session, "INBOX", "Re: Re: Plan");
        var stranger = await FindAsync(session, "INBOX", "Something else");
        var root = await FindAsync(session, "Archive2", "Plan");

        Assert.Equal("root1@vinette.test", reply.ThreadKey);
        Assert.Equal(root.ThreadKey, reply.ThreadKey);
        Assert.Equal("other@vinette.test", stranger.ThreadKey);
    }
}

public sealed class ThreadKeyTests
{
    [Theory]
    [InlineData("<a@x>", "b@x", "c@x", "a@x")]
    [InlineData(null, "<b@x>", "c@x", "b@x")]
    [InlineData(null, null, "c@x", "c@x")]
    [InlineData(" ", "", null, "")]
    public void The_Key_Is_The_First_Reference_Else_What_It_Answers_Else_Itself(string? first, string? inReplyTo, string? id, string expected) =>
        Assert.Equal(expected, ImapMailSession.ThreadKeyOf(first, inReplyTo, id));

    [Fact]
    public void A_Very_Long_Id_Is_Cut() =>
        Assert.Equal(200, ImapMailSession.ThreadKeyOf(null, null, new string('a', 500)).Length);
}
