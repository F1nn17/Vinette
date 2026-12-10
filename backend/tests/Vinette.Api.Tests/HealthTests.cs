using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Vinette.Api.Endpoints;

namespace Vinette.Api.Tests;

public class HealthTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Health_Returns_Ok_And_Version()
    {
        var client = factory.CreateClient();

        var body = await client.GetFromJsonAsync<HealthResponse>("/api/v1/health", TestContext.Current.CancellationToken);

        Assert.NotNull(body);
        Assert.Equal("ok", body.Status);
        Assert.Equal(HealthEndpoints.ProductVersion, body.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+", body.Version);
    }

    [Fact]
    public async Task Unknown_Api_Route_Is_Not_Served_By_Spa_Fallback()
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/nope", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Live_Says_The_Process_Runs_And_Ready_Says_It_Can_Take_Requests()
    {
        var client = factory.CreateClient();

        var live = await client.GetFromJsonAsync<HealthResponse>("/api/v1/health/live", TestContext.Current.CancellationToken);
        var ready = await client.GetFromJsonAsync<HealthResponse>("/api/v1/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal("ok", live!.Status);
        Assert.Equal("ok", ready!.Status);
    }

    private sealed class Broken : IReadinessCheck
    {
        public Task<bool> IsReadyAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    [Fact]
    public async Task A_Part_That_Does_Not_Work_Makes_It_Not_Ready_But_Still_Alive_And_The_Answer_Names_No_Cause()
    {
        using var broken = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IReadinessCheck, Broken>()));
        var client = broken.CreateClient();

        var ready = await client.GetAsync("/api/v1/health/ready", TestContext.Current.CancellationToken);
        var live = await client.GetAsync("/api/v1/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var body = await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("unavailable", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Redis", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    [Fact]
    public async Task A_Data_Directory_That_Cannot_Be_Written_Is_Not_Ready_And_One_That_Can_Is()
    {
        var file = Path.Combine(Path.GetTempPath(), "vinette-not-a-directory-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, "x", TestContext.Current.CancellationToken); // a file where a directory should be
        var good = Path.Combine(Path.GetTempPath(), "vinette-ready-" + Guid.NewGuid().ToString("N"));
        try
        {
            DataDirectoriesReadinessCheck Check(string settings) => new(
                Options.Create(new Vinette.Api.Configuration.KeyStorageOptions()),
                Options.Create(new Vinette.Api.Configuration.SettingsOptions { Path = settings }),
                Options.Create(new Vinette.Api.Configuration.AttachmentsOptions()),
                Options.Create(new Vinette.Api.Configuration.SchedulingOptions()));

            Assert.False(await Check(Path.Combine(file, "settings")).IsReadyAsync(TestContext.Current.CancellationToken));
            Assert.True(await Check(good).IsReadyAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(file);
            if (Directory.Exists(good))
            {
                Directory.Delete(good, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Redis_That_Does_Not_Answer_Is_Not_Ready()
    {
        await using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=300,syncTimeout=300");

        Assert.False(await new RedisReadinessCheck(redis).IsReadyAsync(TestContext.Current.CancellationToken));
    }
}
