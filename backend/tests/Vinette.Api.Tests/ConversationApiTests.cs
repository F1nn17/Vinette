using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>The conversation of a message through the real application against a real Dovecot (VIN-215).</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class ConversationApiTests(DovecotFixture dovecot) : IDisposable
{
    private readonly WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private static string Mail(string id, string subject, string? references, string date) =>
        $"From: a@vinette.test\r\nTo: b@vinette.test\r\nSubject: {subject}\r\nDate: {date}\r\nMessage-ID: <{id}>\r\n"
        + (references is null ? string.Empty : $"In-Reply-To: <{references.Split(' ')[^1].Trim('<', '>')}>\r\nReferences: {references}\r\n")
        + "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nbody\r\n";

    private async Task<(HttpClient Client, string Cookie)> SignInAsync(MailAccount account)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return (client, cookie);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string? cookie, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await client.SendAsync(request, Token);
    }

    [Fact]
    public async Task The_Conversation_Of_An_Answer_Has_The_First_Message_From_Another_Folder()
    {
        var account = await dovecot.CreateAccountAsync($"ca{Guid.NewGuid():N}"[..14], Token);
        await dovecot.CreateFolderAsync(account, "Old", Token);
        await dovecot.SaveRawMessageAsync(account, "Old", Mail("first@vinette.test", "Budget", null, "Mon, 01 Jun 2026 10:00:00 +0000"), Token);
        await dovecot.SaveRawMessageAsync(account, "INBOX", Mail("second@vinette.test", "Re: Budget", "<first@vinette.test>", "Mon, 01 Jun 2026 11:00:00 +0000"), Token);
        var (client, cookie) = await SignInAsync(account);

        var list = JsonElement.Parse(await (await GetAsync(client, cookie, "/api/v1/folders/INBOX/messages")).Content.ReadAsStringAsync(Token));
        var answer = list.GetProperty("items").EnumerateArray().Single();
        var response = await GetAsync(client, cookie, $"/api/v1/messages/{Uri.EscapeDataString(answer.GetProperty("id").GetString()!)}/conversation");
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal("first@vinette.test", answer.GetProperty("threadKey").GetString());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal(["Budget", "Re: Budget"], body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("subject").GetString()));
        Assert.False(body.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Without_A_Session_There_Is_No_Conversation()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await GetAsync(client, null, "/api/v1/messages/SU5CT1guMS4x/conversation");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
