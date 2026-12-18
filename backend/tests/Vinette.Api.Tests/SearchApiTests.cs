using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>Search across folders through the real application against a real Dovecot (VIN-217).</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class SearchApiTests(DovecotFixture dovecot) : IDisposable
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

    [Fact]
    public async Task A_Search_Finds_Messages_With_Their_Folder_And_Says_It_Is_One_Page()
    {
        var (client, cookie) = await SignInAsync();

        var response = await GetAsync(client, cookie, "/api/v1/search?from=news%40lists.example.org&attachment=true");
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        var item = body.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("Weekly news", item.GetProperty("subject").GetString());
        Assert.StartsWith("SU5CT1g", item.GetProperty("id").GetString(), StringComparison.Ordinal); // the id carries the folder (INBOX)
        Assert.Equal(JsonValueKind.Null, body.GetProperty("next").ValueKind);
        Assert.Equal(1, body.GetProperty("total").GetInt32());
        Assert.False(body.GetProperty("truncated").GetBoolean());
        Assert.True(body.GetProperty("foldersSearched").GetInt32() >= 1);
    }

    [Theory]
    [InlineData("/api/v1/search")]
    [InlineData("/api/v1/search?limit=5")]
    [InlineData("/api/v1/search?q=a&since=nope")]
    [InlineData("/api/v1/search?q=a&bogus=1")]
    public async Task What_Is_Not_A_Usable_Search_Is_A_400(string url)
    {
        var (client, cookie) = await SignInAsync();

        var response = await GetAsync(client, cookie, url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_Search_Needs_A_Session()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/search?q=a", Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
