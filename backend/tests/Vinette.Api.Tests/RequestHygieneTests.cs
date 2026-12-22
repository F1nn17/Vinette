using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Vinette.Api.Tests;

/// <summary>
/// A repeated query parameter and the type of every answer (VIN-310, ASVS 5.0 15.3.7 and 4.1.1). The request is checked before the
/// session is: a client that repeats a single-valued parameter gets the same answer whoever it is.
/// </summary>
public sealed class RequestHygieneTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/v1/search?q=a&q=b")]
    [InlineData("/api/v1/search?q=a&in=from&in=body")]
    [InlineData("/api/v1/folders/INBOX/messages?limit=1&limit=2")]
    [InlineData("/api/v1/folders/INBOX/messages?order=oldest&order=newest")]
    [InlineData("/api/v1/calendar/events?from=2026-01-01&from=2026-02-01")]
    [InlineData("/api/v1/health?x=1&x=2")]
    public async Task A_Repeated_Parameter_Is_Refused_Instead_Of_Read_As_The_First_One(string url)
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync(url, Token);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", body.GetProperty("code").GetString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_Folders_Of_A_Search_May_Be_Repeated_Because_That_Is_How_They_Are_Listed()
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/search?q=a&folder=INBOX&folder=Sent", Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode); // past the check, stopped by the missing session
    }

    [Fact]
    public async Task A_Parameter_Of_Another_Place_Than_The_Api_Is_Not_Looked_At()
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync("/branding/logo?x=1&x=2", Token);

        Assert.NotEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/health", "application/json")]
    [InlineData("/api/v1/folders", "application/problem+json")] // refused: no session
    [InlineData("/api/v1/nope", null)]
    [InlineData("/manifest.webmanifest", "application/manifest+json")]
    public async Task Every_Answer_Names_Its_Type_And_Forbids_Guessing_It(string url, string? type)
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync(url, Token);

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        if (type is not null)
        {
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        }

        // Text says its encoding; the other types (JSON) have their own.
        if (response.Content.Headers.ContentType is { MediaType: { } media } contentType && media.StartsWith("text/", StringComparison.Ordinal))
        {
            Assert.Equal("utf-8", contentType.CharSet?.ToLowerInvariant());
        }
    }
}
