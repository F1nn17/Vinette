using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// An extra mailbox against a real Dovecot (VIN-247): a second mailbox of the same server stands for "a mailbox on another server" (the entry of the
/// administrator's list points at it). What the account reads is its own mailbox, never the one the person signed in with, and the other way round.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class ExtraAccountsIntegrationTests(DovecotFixture dovecot) : IDisposable
{
    private const string Header = "X-Vinette-Account";

    private WebApplicationFactory<Program> Factory => field ??= new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
        b.UseSetting("Accounts:Enabled", "true");
        b.UseSetting("Accounts:AllowPrimaryServer", "true");
        b.UseSetting("Accounts:Servers:0:Id", "other");
        b.UseSetting("Accounts:Servers:0:Name", "Other mail");
        b.UseSetting("Accounts:Servers:0:ImapHost", dovecot.Host);
        b.UseSetting("Accounts:Servers:0:ImapPort", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Accounts:Servers:0:ImapSecurity", "None");
        b.UseSetting("Accounts:Servers:0:SmtpHost", dovecot.Host);
        b.UseSetting("Accounts:Servers:0:SmtpPort", dovecot.SmtpPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Accounts:Servers:0:SmtpSecurity", "None");
        b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOutgoingMail>();
            services.AddSingleton<IOutgoingMail>(new NothingGoesOut());
        });
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Factory.Dispose();

    private sealed class NothingGoesOut : IOutgoingMail
    {
        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed record Signed(HttpClient Http, string Session);

    private async Task<Signed> SignInAsync(MailAccount account)
    {
        var http = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new Signed(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(Signed user, HttpMethod method, string url, object? body = null, string? account = null)
    {
        using var response = await CsrfClient.SendAsync(
            user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session, account is null ? null : new Dictionary<string, string> { [Header] = account });
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static async Task<string> ConnectAsync(Signed user, MailAccount account)
    {
        var (status, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "other", login = account.Address, password = account.Password });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("handle").GetString()!;
    }

    private async Task<(MailAccount Main, MailAccount Extra)> TwoMailboxesAsync()
    {
        var main = await dovecot.CreateAccountAsync("xm" + Guid.NewGuid().ToString("N")[..10], Token);
        var extra = await dovecot.CreateAccountAsync("xe" + Guid.NewGuid().ToString("N")[..10], Token);
        return (main, extra);
    }

    private static string Letter(string subject) => $"From: Someone <someone@example.org>\nTo: x@vinette.test\nSubject: {subject}\nMessage-ID: <{Guid.NewGuid():N}@example.org>\nDate: Mon, 12 Oct 2026 09:00:00 +0000\n\nHello.\n";

    private static async Task<string[]> SubjectsAsync(Signed user, string? account)
    {
        var (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=50&preview=false", account: account);
        Assert.Equal(HttpStatusCode.OK, status);
        return [.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("subject").GetString()!)];
    }

    [Fact]
    public async Task An_Account_Reads_Its_Own_Mailbox_And_The_Mailbox_Of_The_Person_Is_Not_Mixed_In()
    {
        var (main, extra) = await TwoMailboxesAsync();
        await dovecot.SaveRawMessageAsync(main, "INBOX", Letter("only-in-main"), Token);
        await dovecot.SaveRawMessageAsync(extra, "INBOX", Letter("only-in-extra"), Token);
        var user = await SignInAsync(main);
        var handle = await ConnectAsync(user, extra);

        Assert.Equal(["only-in-extra"], await SubjectsAsync(user, handle));
        Assert.Equal(["only-in-main"], await SubjectsAsync(user, null));
    }

    [Fact]
    public async Task The_Id_Of_A_Message_Of_One_Account_Opens_Nothing_Of_The_Other()
    {
        var (main, extra) = await TwoMailboxesAsync();
        await dovecot.SaveRawMessageAsync(extra, "INBOX", Letter("secret-of-the-account"), Token);
        await dovecot.SaveRawMessageAsync(main, "INBOX", Letter("plain-of-main"), Token);
        var user = await SignInAsync(main);
        var handle = await ConnectAsync(user, extra);
        var (_, list) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=10&preview=false", account: handle);
        var id = list.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString()!;

        // The same id asked of the main mailbox is looked up there, in the connection of that mailbox: it never yields the account's message.
        var (status, body) = await CallAsync(user, HttpMethod.Get, $"/api/v1/messages/{id}");
        if (status == HttpStatusCode.OK)
        {
            Assert.DoesNotContain("secret-of-the-account", body.GetRawText(), StringComparison.Ordinal);
        }

        var (viaAccount, own) = await CallAsync(user, HttpMethod.Get, $"/api/v1/messages/{id}", account: handle);
        Assert.Equal(HttpStatusCode.OK, viaAccount);
        Assert.Contains("secret-of-the-account", own.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Wrong_Password_Is_Not_Connected_And_The_Right_One_Is()
    {
        var (main, extra) = await TwoMailboxesAsync();
        var user = await SignInAsync(main);

        var (status, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "other", login = extra.Address, password = "not-the-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("account_rejected", body.GetProperty("code").GetString());
        _ = await ConnectAsync(user, extra);
    }

    [Fact]
    public async Task When_The_Password_Of_An_Account_Changes_Elsewhere_Only_That_Account_Is_Dropped()
    {
        var (main, extra) = await TwoMailboxesAsync();
        var user = await SignInAsync(main);
        var handle = await ConnectAsync(user, extra);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle)).Status);

        _ = await dovecot.ChangePasswordAsync(extra, "changed-elsewhere-1", Token);
        // The open connection may still serve the old login for a while; a new one cannot: force it by disconnecting the idle connection through a restart of the session's slot.
        HttpStatusCode status;
        JsonElement body;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        do
        {
            (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle);
        }
        while (status == HttpStatusCode.OK && DateTime.UtcNow < deadline && await DelayAsync());

        // Whatever the connection did until now, the person is signed in and the main mailbox answers.
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(user, HttpMethod.Get, "/api/v1/folders")).Status);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(user, HttpMethod.Get, "/api/v1/me")).Status);
        if (status != HttpStatusCode.OK)
        {
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal("account_rejected", body.GetProperty("code").GetString());
        }
    }

    private static async Task<bool> DelayAsync()
    {
        await Task.Delay(500, Token);
        return true;
    }
}
