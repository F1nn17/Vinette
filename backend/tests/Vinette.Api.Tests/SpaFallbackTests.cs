using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Vinette.Api.Tests;

/// <summary>Which addresses open the application: pages do, files that are not there and the API do not.</summary>
public sealed class SpaFallbackTests : IDisposable
{
    private readonly string webRoot = Path.Combine(Path.GetTempPath(), "vinette-spa-" + Guid.NewGuid().ToString("N"));

    private readonly WebApplicationFactory<Program> factory;

    public SpaFallbackTests()
    {
        Directory.CreateDirectory(webRoot);
        File.WriteAllText(Path.Combine(webRoot, "sw.js"), "self.addEventListener('fetch', () => {});");
        File.WriteAllText(Path.Combine(webRoot, "index.html"), "<!doctype html><html><head><title>x</title><!--vinette-head--></head><body><div id=\"root\"></div></body></html>");
        Directory.CreateDirectory(Path.Combine(webRoot, ".well-known"));
        File.WriteAllText(Path.Combine(webRoot, ".well-known", "security.txt"), "Contact: https://example.org/report\nExpires: 2027-01-01T00:00:00Z\n");
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting(WebHostDefaults.WebRootKey, webRoot));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        factory.Dispose();
        Directory.Delete(webRoot, recursive: true);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/login")]
    [InlineData("/mail/inbox")]
    [InlineData("/mail/inbox?filter=unread")]
    [InlineData("/compose")]
    public async Task A_Page_Of_The_Application_Opens_It(string url)
    {
        var response = await factory.CreateClient().GetAsync(url, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("id=\"vinette-config\"", await response.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/mail/inbox/SU5CT1g.1731000000.42")] // a message id has dots in it
    [InlineData("/mail/inbox/SU5CT1g.1731000000.42?filter=unread")]
    [InlineData("/mail/sent/U2VudA.1.1")]
    [InlineData("/mail/%D0%A0%D0%B0%D0%B1%D0%BE%D1%82%D0%B0/0KDQsNCx0L7RgtCw.7.9")] // a Cyrillic folder
    public async Task A_Link_To_A_Message_Opens_The_Application_After_A_Reload_Or_From_A_Bookmark(string url)
    {
        var response = await factory.CreateClient().GetAsync(url, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("id=\"vinette-config\"", await response.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Security_Txt_Is_Served_As_Plain_Text_Without_A_Session()
    {
        var response = await factory.CreateClient().GetAsync("/.well-known/security.txt", Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.StartsWith("Contact: ", await response.Content.ReadAsStringAsync(Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Service_Worker_Is_Served_As_A_Script_That_The_Browser_Asks_For_Again_Every_Time()
    {
        var response = await factory.CreateClient().GetAsync("/sw.js", Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Equal("/", Assert.Single(response.Headers.GetValues("Service-Worker-Allowed")));
        Assert.Contains("worker-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/assets/missing.js")]
    [InlineData("/missing.css")]
    [InlineData("/favicon.ico")]
    [InlineData("/some/other/file.map")]
    public async Task A_File_That_Is_Not_There_Is_Refused_Not_Answered_With_The_Application(string url)
    {
        var response = await factory.CreateClient().GetAsync(url, Token);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/api/v1/nothing")]
    [InlineData("/api/v1/messages/x.1.1/attachments/9.9.9.9.9")]
    [InlineData("/hubs/nothing")]
    [InlineData("/branding/nothing.1")]
    [InlineData("/metrics/nothing")]
    public async Task The_Api_And_Its_Neighbours_Never_Answer_With_The_Application(string url)
    {
        var response = await factory.CreateClient().GetAsync(url, Token);

        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_Application_Page_Is_Not_Cached_So_A_New_Version_Is_Seen_At_Once()
    {
        var response = await factory.CreateClient().GetAsync("/mail/inbox/SU5CT1g.1.1", Token);

        Assert.Contains("no-cache", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
    }
}
