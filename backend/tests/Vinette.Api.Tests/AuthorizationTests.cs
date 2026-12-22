using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Api.Sessions;

namespace Vinette.Api.Tests;

public sealed class AuthorizationTests : IDisposable
{
    private const string Address = "alice@vinette.test";

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private static readonly string[] ExpectedAnonymousEndpoints =
    [
        "* /mail/{*path}", // the SPA fallback for addresses under /mail, whose message ids contain dots
        "* {*path:nonfile}", // the SPA fallback; it never serves /api, /hubs or /branding
        "GET /api/v1/auth/config", // how people sign in here: the sign-in screen asks before anybody has a session
        "GET /api/v1/auth/oidc/start", // sends the browser to the identity provider (SSO mode); answers 404 in the password mode
        "GET /api/v1/csrf",
        "GET /api/v1/health",
        "GET /api/v1/health/live",
        "GET /api/v1/health/ready",
        "GET /branding/favicon",
        "GET /branding/logo",
        "GET /manifest.webmanifest", // generated from the branding
        "GET /openapi/{documentName}.json", // Development only
        "POST /api/v1/auth/login",
        "POST /api/v1/auth/2fa/passkey/options", // the second step of a sign-in that has passed the password: the waiting sign-in has a cookie but no session yet
        "POST /api/v1/auth/2fa/passkey/verify", // (same)
        "POST /api/v1/auth/2fa/verify", // (same)
        "POST /api/v1/auth/logout",
    ];

    private readonly ManualTimeProvider time = new();
    private readonly WebApplicationFactory<Program> factory;

    public AuthorizationTests()
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);
            }));
    }

    public void Dispose() => factory.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private HttpClient CreateClient() =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

    private async Task<string> SignInAsync(string address = Address, bool rememberMe = false)
    {
        var session = await factory.Services.GetRequiredService<SessionService>()
            .CreateAsync(address, "pw", rememberMe, null, Token);
        return session.Id;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string? sessionCookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (sessionCookie is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie.Name}={sessionCookie}");
        }

        return await client.SendAsync(request, Token);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

    // ---- /me ----

    [Fact]
    public async Task Me_Returns_The_Signed_In_Mailbox()
    {
        var id = await SignInAsync();

        var response = await GetAsync(CreateClient(), "/api/v1/me", id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Address, (await JsonAsync(response)).GetProperty("address").GetString());
    }

    [Fact]
    public async Task Me_Without_A_Session_Is_401_Problem_Json_Without_A_Redirect()
    {
        var response = await GetAsync(CreateClient(), "/api/v1/me");
        var problem = await JsonAsync(response);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("unauthorized", problem.GetProperty("code").GetString());
        Assert.True(response.Headers.Contains("X-Correlation-Id"));
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains("Set-Cookie")); // nothing to clear
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("0123456789012345678901234567890123456789012")] // well-formed shape, unknown session
    public async Task Me_With_An_Unknown_Session_Is_401_And_The_Cookie_Is_Cleared(string cookie)
    {
        var response = await GetAsync(CreateClient(), "/api/v1/me", cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var cleared = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{SessionCookie.Name}=;", cleared, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Me_After_The_Idle_Timeout_Is_401()
    {
        var id = await SignInAsync();
        time.Advance(TimeSpan.FromHours(3));

        var response = await GetAsync(CreateClient(), "/api/v1/me", id);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Requests_Keep_The_Session_Alive_Within_The_Idle_Timeout()
    {
        var id = await SignInAsync();
        var client = CreateClient();

        for (var i = 0; i < 4; i++)
        {
            time.Advance(TimeSpan.FromHours(1.5));
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/me", id)).StatusCode);
        }
    }

    [Fact]
    public async Task Me_After_Logout_Is_401()
    {
        var id = await SignInAsync();
        var client = CreateClient();
        await CsrfClient.SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout", Token, sessionId: id);

        var response = await GetAsync(client, "/api/v1/me", id);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- Default policy ----

    [Theory]
    [InlineData("/api/v1/health")]
    [InlineData("/branding/logo")]
    [InlineData("/some/client/route")]
    public async Task Public_Endpoints_Do_Not_Require_A_Session(string url)
    {
        var response = await GetAsync(CreateClient(), url);

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_Mail_Hub_Requires_A_Session()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hubs/mail/negotiate?negotiateVersion=1");
        request.Headers.Add("Origin", CsrfClient.Origin);

        var response = await CreateClient().SendAsync(request, Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_Fallback_Policy_Requires_An_Authenticated_User()
    {
        var provider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        var fallback = await provider.GetFallbackPolicyAsync();

        Assert.NotNull(fallback);
        Assert.Contains(fallback.Requirements, r => r is Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement);
    }

    /// <summary>
    /// The list of anonymous endpoints is closed: a new endpoint is protected by default, and opening one means
    /// adding it here on purpose (and reviewing why).
    /// </summary>
    [Fact]
    public void Only_The_Expected_Endpoints_Are_Anonymous() =>
        Assert.Equal(ExpectedAnonymousEndpoints.Order(), Anonymous(factory));

    /// <summary>With the back-channel logout of the identity provider turned on (VIN-333) there is one more: it trusts the signature of the provider's token, not a session.</summary>
    [Fact]
    public void Back_Channel_Logout_Adds_One_Anonymous_Endpoint_Only_When_It_Is_Turned_On()
    {
        using var configured = factory.WithWebHostBuilder(b => b
            .UseSetting("Auth:Mode", "Oidc")
            .UseSetting("Auth:Oidc:Authority", "https://idp.test/realms/mail")
            .UseSetting("Auth:Oidc:ClientId", "vinette")
            .UseSetting("Auth:Oidc:ClientSecret", Guid.NewGuid().ToString("N"))
            .UseSetting("Auth:Oidc:BackChannelLogout", "true"));

        Assert.Equal(ExpectedAnonymousEndpoints.Append("POST /api/v1/auth/oidc/backchannel-logout").Order(), Anonymous(configured));
    }

    private static List<string> Anonymous(WebApplicationFactory<Program> app) =>
        [.. app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => $"{string.Join(",", e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])} {e.RoutePattern.RawText}")
            .Order()];
}
