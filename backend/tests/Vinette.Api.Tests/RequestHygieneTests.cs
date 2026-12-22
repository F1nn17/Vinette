using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Vinette.Api.Security;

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
    public async Task The_Addresses_Of_A_Lookup_May_Be_Repeated_Too()
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/recipients/lookup?address=a@example.org&address=b@example.org", Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void Every_Query_Parameter_That_Is_A_List_Is_Named_In_The_Rule()
    {
        // A new endpoint with a parameter like `string[] ids` would be refused as a repeated parameter: it must be named in SingleValuedQuery.Lists on purpose.
        var endpoints = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>();
        foreach (var endpoint in endpoints.Where(e => e.RoutePattern.RawText?.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) == true))
        {
            var method = endpoint.Metadata.OfType<System.Reflection.MethodInfo>().FirstOrDefault();
            foreach (var parameter in method?.GetParameters() ?? [])
            {
                var element = parameter.ParameterType.IsArray ? parameter.ParameterType.GetElementType() : parameter.ParameterType.IsGenericType && Nullable.GetUnderlyingType(parameter.ParameterType) is null ? parameter.ParameterType.GetGenericArguments()[0] : null;
                var isList = parameter.ParameterType != typeof(string) && element is not null && (element == typeof(string) || element.IsPrimitive); // services are not query parameters
                var fromRoute = endpoint.RoutePattern.Parameters.Any(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                var isBody = endpoint.Metadata.OfType<Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata>().Any();
                if (isList && !fromRoute && !isBody)
                {
                    Assert.True(SingleValuedQuery.IsList(endpoint.RoutePattern.RawText!, parameter.Name!), $"{endpoint.RoutePattern.RawText}: the list parameter {parameter.Name} is not named in SingleValuedQuery.Lists");
                }
            }
        }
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
