using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vinette.Api.Errors;
using Vinette.Api.Storage;

namespace Vinette.Api.Tests;

/// <summary>VIN-294: a document of a newer version is a plain 503 for the caller (no names, no versions in the body) and no hint to retry.</summary>
public sealed class StoredDataVersionExceptionHandlerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_Document_Of_A_Newer_Version_Is_A_503_That_Says_Nothing_About_The_Data()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Services.AddVinetteProblemDetails();
        await using var app = builder.Build();
        app.UseVinetteProblemDetails();
        app.MapGet("/newer", (Func<IResult>)(() => throw new UnsupportedDocumentVersionException(5, 1)));
        await app.StartAsync(Token);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(new Uri("/newer", UriKind.Relative), Token);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(response.Headers.Contains("Retry-After"));
        var body = await response.Content.ReadAsStringAsync(Token);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("service_unavailable", json.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("version", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("5", json.RootElement.GetProperty("title").GetString()!, StringComparison.Ordinal);
    }
}
