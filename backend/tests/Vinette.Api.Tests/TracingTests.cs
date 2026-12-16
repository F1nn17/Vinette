using System.Diagnostics;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;

namespace Vinette.Api.Tests;

public sealed class TracingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Tracing_Is_Off_Unless_A_Collector_Is_Configured()
    {
        using var factory = new WebApplicationFactory<Program>();
        var response = await factory.CreateClient().GetAsync("/api/v1/health/live", Token);

        Assert.True(response.IsSuccessStatusCode);
        Assert.False(new TracingOptions().Enabled);
    }

    [Fact]
    public async Task With_A_Collector_The_Application_Starts_And_Serves_Even_When_The_Collector_Is_Not_There()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Tracing:OtlpEndpoint", "http://127.0.0.1:1"); // nothing listens: a lost trace must never hurt a request
            b.UseSetting("Tracing:SampleRatio", "1");
        });

        var response = await factory.CreateClient().GetAsync("/api/v1/health/live", Token);

        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Pushing_Metrics_To_The_Collector_Does_Not_Stop_The_Application_When_The_Collector_Is_Not_There()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Tracing:OtlpEndpoint", "http://127.0.0.1:1");
            b.UseSetting("Tracing:ExportMetrics", "true");
        });

        var response = await factory.CreateClient().GetAsync("/api/v1/health/live", Token);

        Assert.True(response.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://collector:4317")]
    [InlineData("/relative")]
    public void A_Collector_Address_That_Is_Not_Http_Fails_Startup(string endpoint) =>
        StartupFailure.AssertOptionsInvalid(b => b.UseSetting("Tracing:OtlpEndpoint", endpoint));

    [Theory]
    [InlineData("-0.1")]
    [InlineData("1.5")]
    public void A_Sample_Ratio_Outside_Zero_To_One_Fails_Startup(string ratio) =>
        StartupFailure.AssertOptionsInvalid(b =>
        {
            b.UseSetting("Tracing:OtlpEndpoint", "http://collector:4317");
            b.UseSetting("Tracing:SampleRatio", ratio);
        });

    [Fact]
    public void A_Finished_Span_Keeps_Only_The_Safe_Tags()
    {
        using var source = new ActivitySource("Vinette.Tests.Tracing");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var span = source.StartActivity("GET /api/v1/messages/{uid}")!;
        _ = span.SetTag("http.request.method", "GET");
        _ = span.SetTag("http.route", "/api/v1/messages/{uid}");
        _ = span.SetTag("http.response.status_code", 200);
        _ = span.SetTag("url.path", "/api/v1/messages/Secret.folder.42");
        _ = span.SetTag("url.query", "q=a@b.example");
        _ = span.SetTag("user_agent.original", "Mozilla");
        _ = span.SetTag("client.address", "203.0.113.9");
        _ = span.SetTag("http.request.header.cookie", "sid=x");

        new RequestTagsProcessor().OnEnd(span);

        var keys = span.TagObjects.Select(t => t.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(["http.request.method", "http.response.status_code", "http.route"], keys);
    }
}
