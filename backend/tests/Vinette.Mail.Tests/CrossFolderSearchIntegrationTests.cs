using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>
/// Search across folders against a real Dovecot (VIN-217): INBOX holds the first twelve test mails and "Work" three more, so one search has to look in both.
/// There is no full-text index in this test server, so the fuzzy search of VIN-222 is covered by the unit tests of the command.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class CrossFolderSearchIntegrationTests(DovecotFixture dovecot)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly string[] InboxFixtures =
    [
        "01-plain-ascii.eml", "02-utf8-qp-alternative.eml", "03-koi8r-8bit.eml", "04-windows1251-qp.eml", "05-utf8-base64.eml",
        "06-nested-multipart.eml", "07-inline-image-cid.eml", "08-attachments-unicode-names.eml", "09-attached-rfc822.eml", "10-malicious-html.eml",
        "11-dangerous-attachments.eml", "12-external-resources.eml",
    ];

    private static readonly string[] WorkFixtures = ["13-html-only.eml", "16-auth-results-pass.eml", "21-list-unsubscribe.eml"];

    private async Task<MailAccount> MailboxAsync()
    {
        var account = await dovecot.CreateAccountAsync($"xs{Guid.NewGuid():N}"[..14], Token);
        await dovecot.CreateFolderAsync(account, "Work", Token);
        foreach (var fixture in InboxFixtures)
        {
            await dovecot.SaveFixtureAsync(account, "INBOX", fixture, Token);
        }

        foreach (var fixture in WorkFixtures)
        {
            await dovecot.SaveFixtureAsync(account, "Work", fixture, Token);
        }

        return account;
    }

    private async Task<MessageSearchResult> SearchAsync(MailAccount account, MessageSearchRequest request)
    {
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        await using var session = await factory.OpenAsync(new MailCredentials("s", account.Address, account.Password), Token);
        return await session.SearchMessagesAsync(request, Token);
    }

    private static MessageSearchRequest Request(
        IReadOnlyList<string>? folders = null,
        string? text = null,
        MessageSearchScope scope = MessageSearchScope.All,
        string? from = null,
        DateOnly? since = null,
        DateOnly? before = null,
        long? min = null,
        long? max = null,
        bool attachment = false,
        bool unread = false,
        int limit = 100) =>
        new(folders, text is null ? null : MessageSearch.Terms(text), scope, from, since, before, min, max, attachment, unread, false, limit);

    private static string[] Subjects(MessageSearchResult result) => [.. result.Items.Select(i => i.Subject)];

    [Fact]
    public async Task One_Search_Looks_In_Every_Folder_And_Says_Where_Each_Message_Is()
    {
        var account = await MailboxAsync();

        var result = await SearchAsync(account, Request(text: "brief", scope: MessageSearchScope.Body));

        Assert.Contains("Weekly news", Subjects(result));
        Assert.All(result.Items, i => Assert.Equal("Work", i.Id.Folder)); // INBOX has no such message: what is found is in the other folder
        Assert.True(result.FoldersSearched >= 2);
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Cyrillic_Words_Are_Found_Whatever_The_Encoding_And_The_Folder()
    {
        var account = await MailboxAsync();

        var result = await SearchAsync(account, Request(text: "привет", scope: MessageSearchScope.Subject));

        Assert.Contains("Привет, мир", Subjects(result));
    }

    [Fact]
    public async Task The_Folders_Can_Be_Chosen()
    {
        var account = await MailboxAsync();

        var inbox = await SearchAsync(account, Request(folders: ["INBOX"], from: "example.org"));
        var work = await SearchAsync(account, Request(folders: ["Work"], from: "example.org"));

        Assert.All(inbox.Items, i => Assert.Equal("INBOX", i.Id.Folder));
        Assert.All(work.Items, i => Assert.Equal("Work", i.Id.Folder));
        Assert.NotEmpty(inbox.Items);
        Assert.NotEmpty(work.Items);
    }

    [Fact]
    public async Task The_Sender_The_Period_And_The_Size_Narrow_The_Search()
    {
        var account = await MailboxAsync();
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));

        var bySender = await SearchAsync(account, Request(from: "news@lists.example.org"));
        var future = await SearchAsync(account, Request(from: "example.org", since: tomorrow));
        var past = await SearchAsync(account, Request(from: "example.org", before: tomorrow));
        var big = await SearchAsync(account, Request(from: "example.org", min: 100_000_000));
        var small = await SearchAsync(account, Request(from: "example.org", max: 100_000_000));

        Assert.Equal(["Weekly news"], Subjects(bySender));
        Assert.Empty(future.Items);
        Assert.NotEmpty(past.Items);
        Assert.Empty(big.Items);
        Assert.Equal(past.Items.Count, small.Items.Count);
    }

    [Fact]
    public async Task Only_Messages_With_A_File_Are_Kept_When_Asked()
    {
        var account = await MailboxAsync();

        var result = await SearchAsync(account, Request(from: "example.org", attachment: true));

        Assert.NotEmpty(result.Items);
        Assert.All(result.Items, i => Assert.True(i.HasAttachments));
        Assert.Contains("Weekly news", Subjects(result));
        Assert.DoesNotContain("Plain ASCII message", Subjects(result));
    }

    [Fact]
    public async Task The_Newest_Come_First_And_A_Short_Limit_Says_The_Answer_Is_Cut()
    {
        var account = await MailboxAsync();

        var result = await SearchAsync(account, Request(from: "example.org", limit: 3));

        Assert.Equal(3, result.Items.Count);
        Assert.True(result.Truncated);
        Assert.Equal(result.Items.OrderByDescending(i => i.Date).Select(i => i.Id), result.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task A_Folder_That_Is_Not_There_Is_Left_Out_And_Nothing_Is_Invented()
    {
        var account = await MailboxAsync();

        var result = await SearchAsync(account, Request(folders: ["Nowhere"], from: "example.org"));

        Assert.Empty(result.Items);
        Assert.Equal(0, result.FoldersSearched);
    }

    [Fact]
    public async Task The_Trash_Is_Not_Searched_Unless_It_Is_Named()
    {
        var account = await MailboxAsync();
        await dovecot.SaveFixtureAsync(account, "Trash", "01-plain-ascii.eml", Token);

        var byDefault = await SearchAsync(account, Request(text: "plain message", scope: MessageSearchScope.Body));
        var named = await SearchAsync(account, Request(folders: ["Trash"], text: "plain message", scope: MessageSearchScope.Body));

        Assert.DoesNotContain(byDefault.Items, i => i.Id.Folder == "Trash");
        Assert.Contains(named.Items, i => i.Id.Folder == "Trash");
    }
}
