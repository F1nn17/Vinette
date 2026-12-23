using Vinette.Core;
using Vinette.Core.Filters;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>The filters of a mailbox against a real Dovecot with Pigeonhole: kept through ManageSieve, run when a mail is delivered, a script of someone else left alone.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class ManageSieveFiltersIntegrationTests(DovecotFixture dovecot)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ManageSieveFilters Filters() => new(new ManageSieveSettings(dovecot.Host, dovecot.ManageSievePort, ConnectionSecurity.StartTls, TimeSpan.FromSeconds(30), AllowInvalidCertificate: true));

    private static MailCredentials Credentials(MailAccount account) => new("s", account.Address, account.Password);

    private async Task<MailAccount> NewAccountAsync() => await dovecot.CreateAccountAsync($"sv{Guid.NewGuid():N}"[..14], Token);

    private static FilterRule MoveRule(string from, string folder) => new(
        "Move",
        true,
        true,
        [new FilterCondition(FilterField.From, null, FilterOperator.Contains, from)],
        [new FilterAction(FilterActionType.MoveTo, folder), new FilterAction(FilterActionType.MarkRead, null)],
        true);

    private static string Mail(string from, string subject, string to = "me@vinette.test") => $"From: {from}\nTo: {to}\nSubject: {subject}\nMessage-ID: <{Guid.NewGuid():N}@example.org>\nDate: Mon, 14 Dec 2026 10:00:00 +0000\n\nHello\n";

    [Fact]
    public async Task A_Mailbox_Without_A_Script_Has_Empty_Settings()
    {
        var account = await NewAccountAsync();

        var state = await Filters().GetAsync(Credentials(account), Token);

        Assert.Null(state.Foreign);
        Assert.Empty(state.Settings.Rules);
    }

    [Fact]
    public async Task Saved_Settings_Are_Read_Back_And_Run_On_Delivery()
    {
        var account = await NewAccountAsync();
        await dovecot.CreateFolderAsync(account, "News", Token);
        var filters = Filters();

        await filters.SaveAsync(Credentials(account), FilterSettings.Empty with { Rules = [MoveRule("news@example.org", "News")] }, Token);
        var state = await filters.GetAsync(Credentials(account), Token);
        await dovecot.DeliverAsync(account, "news@example.org", Mail("News <news@example.org>", "Weekly"), Token);
        await dovecot.DeliverAsync(account, "friend@example.org", Mail("Friend <friend@example.org>", "Hi"), Token);

        Assert.Null(state.Foreign);
        Assert.Equal("Move", Assert.Single(state.Settings.Rules).Name);
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        await using var session = await factory.OpenAsync(Credentials(account), Token);
        var folders = await session.GetFoldersAsync(Token);
        var news = Assert.Single(folders, f => f.Path == "News");
        Assert.Equal(1, news.Total);
        Assert.Equal(0, news.Unread); // marked as read by the rule
        Assert.Equal(1, Assert.Single(folders, f => f.Path == "INBOX").Total);
    }

    [Fact]
    public async Task A_Rule_That_Is_Off_Does_Not_Run()
    {
        var account = await NewAccountAsync();
        await dovecot.CreateFolderAsync(account, "News", Token);
        var filters = Filters();
        await filters.SaveAsync(Credentials(account), FilterSettings.Empty with { Rules = [MoveRule("news@example.org", "News") with { Enabled = false }] }, Token);

        await dovecot.DeliverAsync(account, "news@example.org", Mail("news@example.org", "Weekly"), Token);

        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        await using var session = await factory.OpenAsync(Credentials(account), Token);
        var folders = await session.GetFoldersAsync(Token);
        Assert.Equal(0, Assert.Single(folders, f => f.Path == "News").Total);
        Assert.Single((await filters.GetAsync(Credentials(account), Token)).Settings.Rules);
    }

    [Fact]
    public async Task A_Script_Of_Someone_Else_Is_Shown_And_Never_Replaced()
    {
        var account = await NewAccountAsync();
        var script = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("require [\"fileinto\"];\nif header :contains \"subject\" \"x\" { fileinto \"X\"; }\n"));
        await dovecot.DoveadmShellAsync($"echo {script} | base64 -d | doveadm sieve put -u {account.Address} -a hand", Token);
        var filters = Filters();

        var state = await filters.GetAsync(Credentials(account), Token);
        await Assert.ThrowsAsync<FiltersForeignScriptException>(() => filters.SaveAsync(Credentials(account), FilterSettings.Empty, Token));

        Assert.Equal("hand", state.Foreign?.Name);
        Assert.Contains("fileinto", state.Foreign!.Text, StringComparison.Ordinal);
        Assert.Empty(state.Settings.Rules);
        Assert.Contains("fileinto", (await filters.GetAsync(Credentials(account), Token)).Foreign!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Script_Of_Vinette_Edited_By_Hand_Is_Foreign()
    {
        var account = await NewAccountAsync();
        var filters = Filters();
        await filters.SaveAsync(Credentials(account), FilterSettings.Empty with { Rules = [MoveRule("a@b.c", "INBOX")] }, Token);
        var text = (await filters.GetAsync(Credentials(account), Token)).Settings;
        Assert.Single(text.Rules);
        var edited = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(SieveScript.Build(text, account.Address) + "discard;\n"));

        await dovecot.DoveadmShellAsync($"echo {edited} | base64 -d | doveadm sieve put -u {account.Address} -a {SieveScript.Name}", Token);
        var state = await filters.GetAsync(Credentials(account), Token);

        Assert.NotNull(state.Foreign);
    }

    [Fact]
    public async Task A_Script_The_Server_Does_Not_Understand_Is_Refused_And_The_Old_One_Stays()
    {
        var account = await NewAccountAsync();
        var filters = Filters();
        await filters.SaveAsync(Credentials(account), FilterSettings.Empty with { Rules = [MoveRule("a@b.c", "INBOX")] }, Token);

        await using (var client = await ManageSieveClient.ConnectAsync(dovecot.Host, dovecot.ManageSievePort, implicitTls: false, startTls: true, ImapAuthenticator.AcceptAnyCertificate, checkRevocation: true, TimeSpan.FromSeconds(30), Token))
        {
            await client.AuthenticateAsync(account.Address, account.Password, Token);
            var refused = await Assert.ThrowsAsync<ManageSieveException>(() => client.PutScriptAsync(SieveScript.Name, "this is not sieve;\n", Token));
            Assert.True(refused.Refused);
            Assert.DoesNotContain("not sieve", refused.Message, StringComparison.Ordinal); // what the server quoted is not passed on
        }

        Assert.Equal("Move", Assert.Single((await filters.GetAsync(Credentials(account), Token)).Settings.Rules).Name);
    }

    [Fact]
    public async Task A_Wrong_Password_Is_Unavailable_Not_A_Crash()
    {
        var account = await NewAccountAsync();

        await Assert.ThrowsAsync<FiltersUnavailableException>(() => Filters().GetAsync(new MailCredentials("s", account.Address, "wrong"), Token));
    }

    [Fact]
    public async Task An_Automatic_Answer_Goes_Once_To_One_Sender()
    {
        var account = await NewAccountAsync();
        var sender = await NewAccountAsync();
        await Filters().SaveAsync(Credentials(account), FilterSettings.Empty with { Vacation = new Vacation(true, "Away", "I am away.", 7, null, null) }, Token);

        await dovecot.DeliverAsync(account, sender.Address, Mail(sender.Address, "First", account.Address), Token);
        await dovecot.DeliverAsync(account, sender.Address, Mail(sender.Address, "Second", account.Address), Token);

        // The answer is sent by the server's own mail system and lands in the sender's mailbox.
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        var deadline = DateTime.UtcNow.AddSeconds(40);
        var answers = 0;
        while (DateTime.UtcNow < deadline && answers == 0)
        {
            await Task.Delay(1000, Token);
            await using var session = await factory.OpenAsync(Credentials(sender), Token);
            answers = (await session.GetFoldersAsync(Token)).Single(f => f.Path == "INBOX").Total;
        }

        await Task.Delay(3000, Token); // a second answer, if there were one, would be here by now
        await using var again = await factory.OpenAsync(Credentials(sender), Token);
        Assert.Equal(1, (await again.GetFoldersAsync(Token)).Single(f => f.Path == "INBOX").Total);
    }

    [Fact]
    public async Task An_Automatic_Answer_Outside_Its_Period_Is_Not_Sent()
    {
        var account = await NewAccountAsync();
        var sender = await NewAccountAsync();
        var past = new Vacation(true, "Away", "I was away.", 7, DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-5));
        await Filters().SaveAsync(Credentials(account), FilterSettings.Empty with { Vacation = past }, Token);

        await dovecot.DeliverAsync(account, sender.Address, Mail(sender.Address, "Hi", account.Address), Token);

        await Task.Delay(8000, Token);
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        await using var session = await factory.OpenAsync(Credentials(sender), Token);
        Assert.Equal(0, (await session.GetFoldersAsync(Token)).Single(f => f.Path == "INBOX").Total);
    }
}
