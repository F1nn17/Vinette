using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>All headers, the mail as a file, the zip of attachments and the unsubscribe offer, through the real application against a real Dovecot.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class MessageToolsApiTests(DovecotFixture dovecot) : IDisposable
{
    private readonly WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private async Task<(HttpClient Client, string Cookie)> SignInAsync()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = DovecotFixture.Bob.Address, password = DovecotFixture.Bob.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return (client, cookie);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string cookie, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request, Token);
    }

    private async Task<(HttpClient Client, string Cookie, string Id)> MessageAsync(string subject)
    {
        var (client, cookie) = await SignInAsync();
        var list = JsonElement.Parse(await (await GetAsync(client, cookie, "/api/v1/folders/INBOX/messages?limit=100&preview=false")).Content.ReadAsStringAsync(Token));
        var id = list.GetProperty("items").EnumerateArray().First(i => i.GetProperty("subject").GetString() == subject).GetProperty("id").GetString()!;
        return (client, cookie, id);
    }

    [Fact]
    public async Task The_Headers_Are_Listed_As_Text()
    {
        var (client, cookie, id) = await MessageAsync("Weekly news");

        var response = await GetAsync(client, cookie, $"/api/v1/messages/{id}/headers");
        var items = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("items");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        var unsubscribe = items.EnumerateArray().Single(h => h.GetProperty("name").GetString() == "List-Unsubscribe");
        Assert.Contains("https://lists.example.org/u/abc123", unsubscribe.GetProperty("value").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(items.EnumerateArray(), h => h.GetProperty("value").GetString()!.Contains("This week in brief", StringComparison.Ordinal)); // only the headers
    }

    [Fact]
    public async Task The_Mail_Is_A_Download_Named_After_Its_Subject_And_Is_The_Mail_As_It_Is()
    {
        var (client, cookie, id) = await MessageAsync("Weekly news");

        var response = await GetAsync(client, cookie, $"/api/v1/messages/{id}/source");
        var text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("Weekly news.eml", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("default-src 'none'", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains("Subject: Weekly news", text, StringComparison.Ordinal);
        Assert.Contains("This week in brief.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Attachments_Come_In_One_Zip_With_Flat_Unique_Names()
    {
        var (client, cookie, id) = await MessageAsync("Weekly news");

        var response = await GetAsync(client, cookie, $"/api/v1/messages/{id}/attachments-archive");
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Token)), ZipArchiveMode.Read);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(["evil.txt", "notes (2).txt", "notes.txt"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal)); // no path, no clash
        using var first = new StreamReader(zip.GetEntry("notes.txt")!.Open());
        Assert.Equal("first notes", await first.ReadToEndAsync(Token));
    }

    [Fact]
    public async Task A_Message_Without_Attachments_Has_No_Archive()
    {
        var (client, cookie, id) = await MessageAsync("Plain ASCII message");

        var response = await GetAsync(client, cookie, $"/api/v1/messages/{id}/attachments-archive");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_Message_Carries_The_Offer_And_Others_Do_Not()
    {
        var (client, cookie, id) = await MessageAsync("Weekly news");
        var (_, _, plain) = await MessageAsync("Plain ASCII message");

        var offered = JsonElement.Parse(await (await GetAsync(client, cookie, $"/api/v1/messages/{id}")).Content.ReadAsStringAsync(Token)).GetProperty("unsubscribe");
        var none = JsonElement.Parse(await (await GetAsync(client, cookie, $"/api/v1/messages/{plain}")).Content.ReadAsStringAsync(Token));

        Assert.Equal("one_click", offered.GetProperty("method").GetString());
        Assert.Equal("lists.example.org", offered.GetProperty("target").GetString());
        Assert.True(!none.TryGetProperty("unsubscribe", out var absent) || absent.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task A_Message_That_Offers_Nothing_Cannot_Be_Unsubscribed_From()
    {
        var (client, cookie, id) = await MessageAsync("Plain ASCII message");
        using var response = await CsrfClient.SendAsync(client, HttpMethod.Post, $"/api/v1/messages/{id}/unsubscribe", Token, sessionId: cookie[(SessionCookie.Name.Length + 1)..]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task All_Of_It_Needs_A_Session()
    {
        var client = factory.CreateClient();

        foreach (var path in new[] { "headers", "source", "attachments-archive" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/v1/messages/SU5CT1g.1.1/{path}", Token)).StatusCode);
        }

        using var post = await CsrfClient.SendAsync(client, HttpMethod.Post, "/api/v1/messages/SU5CT1g.1.1/unsubscribe", Token);
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
    }
}
