using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>Postponing mail, reminders and "Not spam" through the real application against a real Dovecot (VIN-221, VIN-219).</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class SnoozeApiTests(DovecotFixture dovecot) : IDisposable
{
    private readonly WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private static string Mail(string subject) =>
        $"From: a@vinette.test\r\nTo: b@vinette.test\r\nSubject: {subject}\r\nDate: Mon, 01 Jun 2026 10:00:00 +0000\r\nMessage-ID: <{Guid.NewGuid():N}@vinette.test>\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\n\r\nbody\r\n";

    private async Task<(HttpClient Client, string Cookie, MailAccount Account)> SignInAsync(string prefix)
    {
        var account = await dovecot.CreateAccountAsync($"{prefix}{Guid.NewGuid():N}"[..14], Token);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return (client, cookie, account);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string cookie, HttpMethod method, string url, object? body = null)
    {
        var session = cookie[(SessionCookie.Name.Length + 1)..];
        return await CsrfClient.SendAsync(client, method, url, Token, body is null ? null : new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), session);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

    private static async Task<string> FirstIdAsync(HttpClient client, string cookie, string folder)
    {
        var list = await JsonAsync(await SendAsync(client, cookie, HttpMethod.Get, $"/api/v1/folders/{Uri.EscapeDataString(folder)}/messages"));
        return list.GetProperty("items").EnumerateArray().First().GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task A_Message_Is_Postponed_To_The_Snoozed_Folder_And_Waking_Early_Brings_Nothing()
    {
        var (client, cookie, account) = await SignInAsync("sa");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("Think about it"), Token);
        var id = await FirstIdAsync(client, cookie, "INBOX");

        var response = await SendAsync(client, cookie, HttpMethod.Post, "/api/v1/messages/snooze", new { ids = new[] { id }, until = DateTimeOffset.UtcNow.AddHours(2) });
        var wake = await SendAsync(client, cookie, HttpMethod.Post, "/api/v1/snooze/wake");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await JsonAsync(response)).GetProperty("snoozed").GetInt32());
        Assert.Equal(HttpStatusCode.OK, wake.StatusCode);
        var woken = await JsonAsync(wake);
        Assert.Equal(0, woken.GetProperty("woken").GetInt32());
        Assert.Equal(0, woken.GetProperty("reminded").GetInt32());
        var folders = await JsonAsync(await SendAsync(client, cookie, HttpMethod.Get, "/api/v1/folders"));
        Assert.Contains(folders.GetProperty("folders").EnumerateArray(), f => f.GetProperty("path").GetString() == "Snoozed");
        Assert.Equal("Think about it", (await JsonAsync(await SendAsync(client, cookie, HttpMethod.Get, "/api/v1/folders/Snoozed/messages"))).GetProperty("items")[0].GetProperty("subject").GetString());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(400)]
    public async Task A_Time_In_The_Past_Or_Over_A_Year_Away_Is_Refused(int days)
    {
        var (client, cookie, account) = await SignInAsync("sb");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("Not now"), Token);
        var id = await FirstIdAsync(client, cookie, "INBOX");

        var response = await SendAsync(client, cookie, HttpMethod.Post, "/api/v1/messages/snooze", new { ids = new[] { id }, until = DateTimeOffset.UtcNow.AddDays(days).AddSeconds(-5) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", (await JsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_Reminder_Is_Only_For_A_Sent_Message_And_Only_Within_A_Month()
    {
        var (client, cookie, account) = await SignInAsync("sc");
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("Incoming"), Token);
        var id = await FirstIdAsync(client, cookie, "INBOX");

        var notSent = await SendAsync(client, cookie, HttpMethod.Post, $"/api/v1/messages/{Uri.EscapeDataString(id)}/remind", new { days = 3 });
        var tooFar = await SendAsync(client, cookie, HttpMethod.Post, $"/api/v1/messages/{Uri.EscapeDataString(id)}/remind", new { days = 31 });

        Assert.Equal(HttpStatusCode.Conflict, notSent.StatusCode);
        Assert.Equal("not_in_sent", (await JsonAsync(notSent)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, tooFar.StatusCode);
    }

    [Fact]
    public async Task Not_Spam_Takes_A_Message_Out_Of_The_Spam_Folder_Back_To_The_Inbox_One_By_One_And_In_A_Batch()
    {
        var (client, cookie, account) = await SignInAsync("sd");
        await dovecot.SaveRawMessageAsync(account, "Junk", Mail("Wrongly caught"), Token);
        await dovecot.SaveRawMessageAsync(account, "Junk", Mail("Also wrongly caught"), Token);
        var list = await JsonAsync(await SendAsync(client, cookie, HttpMethod.Get, "/api/v1/folders/Junk/messages"));
        var ids = list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();

        var one = await SendAsync(client, cookie, HttpMethod.Post, $"/api/v1/messages/{Uri.EscapeDataString(ids[0])}/not-spam");
        var batch = await SendAsync(client, cookie, HttpMethod.Post, "/api/v1/messages/batch", new { ids = new[] { ids[1] }, action = "notspam" });

        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal(HttpStatusCode.OK, batch.StatusCode);
        var inbox = await JsonAsync(await SendAsync(client, cookie, HttpMethod.Get, "/api/v1/folders/INBOX/messages"));
        Assert.Equal(2, inbox.GetProperty("items").GetArrayLength());
        Assert.Equal(0, (await JsonAsync(await SendAsync(client, cookie, HttpMethod.Get, "/api/v1/folders/Junk/messages"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Without_A_Session_There_Is_No_Postponing()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await CsrfClient.PostJsonAsync(client, "/api/v1/snooze/wake", new { }, Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
