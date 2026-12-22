using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Sessions;

namespace Vinette.Api.Tests;

/// <summary>OpenID Connect Back-Channel Logout (VIN-333, ADR-0038).</summary>
public sealed partial class OidcSignInTests
{
    private const string LogoutPath = "/api/v1/auth/oidc/backchannel-logout";

    private async Task<string> SignedInAsync(HttpClient client, string? sid, string subject = "user-1")
    {
        provider.SessionAtProvider = sid;
        provider.Subject = subject;
        return SessionIdOf(await SignInAsync(client))!;
    }

    /// <summary>As the provider sends it: a form, with no cookie and no Origin.</summary>
    private static async Task<HttpResponseMessage> LogoutAsync(HttpClient client, string token) =>
        await client.PostAsync(LogoutPath, new FormUrlEncodedContent([new("logout_token", token)]), Token);

    private static async Task<bool> IsAliveAsync(HttpClient client, string session) => (await MeAsync(client, session)).IsSuccessStatusCode;

    [Fact]
    public async Task A_Logout_Token_With_A_Sid_Ends_That_Sign_In_Only()
    {
        Rebuild(("Auth:Oidc:BackChannelLogout", "true"));
        var client = CreateClient();
        var laptop = await SignedInAsync(client, "sid-1");
        var phone = await SignedInAsync(client, "sid-2");

        var response = await LogoutAsync(client, provider.LogoutToken(time.GetUtcNow(), "sid-1", sub: null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.False(await IsAliveAsync(client, laptop));
        Assert.True(await IsAliveAsync(client, phone));
        var recorded = Assert.Single(audit.Events, e => e.Type == "auth.backchannel_logout");
        Assert.Equal(("succeeded", "alice@vinette.test"), (recorded.Outcome, recorded.Actor));
    }

    [Fact]
    public async Task A_Logout_Token_With_A_Sub_Ends_Every_Sign_In_Of_That_Person_And_Nobody_Else()
    {
        Rebuild(("Auth:Oidc:BackChannelLogout", "true"));
        var client = CreateClient();
        var laptop = await SignedInAsync(client, "sid-1");
        var phone = await SignedInAsync(client, null);
        provider.Email = "bob@vinette.test";
        var bob = await SignedInAsync(client, "sid-3", "user-2");

        var other = await LogoutAsync(client, provider.LogoutToken(time.GetUtcNow(), sid: null, "somebody-else"));
        var mismatch = await LogoutAsync(client, provider.LogoutToken(time.GetUtcNow(), "sid-1", "user-2"));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (other.StatusCode, mismatch.StatusCode));
        Assert.True(await IsAliveAsync(client, laptop));
        Assert.True(await IsAliveAsync(client, bob));

        _ = (await LogoutAsync(client, provider.LogoutToken(time.GetUtcNow(), sid: null, "user-1"))).EnsureSuccessStatusCode();

        Assert.False(await IsAliveAsync(client, laptop));
        Assert.False(await IsAliveAsync(client, phone));
        Assert.True(await IsAliveAsync(client, bob));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("unsigned")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("old")]
    [InlineData("future")]
    [InlineData("no_events")]
    [InlineData("other_event")]
    [InlineData("nonce")]
    [InlineData("no_subject")]
    [InlineData("no_jti")]
    public async Task A_Logout_Token_That_Fails_A_Check_Ends_Nothing(string flaw)
    {
        Rebuild(("Auth:Oidc:BackChannelLogout", "true"));
        var client = CreateClient();
        var session = await SignedInAsync(client, "sid-1");
        var now = time.GetUtcNow();
        var token = flaw switch
        {
            "signature" => provider.LogoutToken(now, "sid-1", null, unknownKey: true),
            "unsigned" => provider.LogoutToken(now, "sid-1", null)[..(provider.LogoutToken(now, "sid-1", null).LastIndexOf('.') + 1)],
            "issuer" => provider.LogoutToken(now, "sid-1", null, issuer: "https://other.test"),
            "audience" => provider.LogoutToken(now, "sid-1", null, audience: "another-client"),
            "old" => provider.LogoutToken(now.AddMinutes(-10), "sid-1", null),
            "future" => provider.LogoutToken(now.AddMinutes(10), "sid-1", null),
            "no_events" => provider.LogoutToken(now, "sid-1", null, c => c["events"] = null),
            "other_event" => provider.LogoutToken(now, "sid-1", null, c => c["events"] = new Dictionary<string, object> { ["urn:other"] = new Dictionary<string, object>() }),
            "nonce" => provider.LogoutToken(now, "sid-1", null, c => c["nonce"] = "n"),
            "no_subject" => provider.LogoutToken(now, null, null),
            _ => provider.LogoutToken(now, "sid-1", null, c => c["jti"] = null),
        };

        var response = await LogoutAsync(client, token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(await IsAliveAsync(client, session));
        Assert.Contains(audit.Events, e => e is { Type: "auth.backchannel_logout", Outcome: "refused" });
    }

    [Fact]
    public async Task A_Logout_Token_Is_Taken_Once()
    {
        Rebuild(("Auth:Oidc:BackChannelLogout", "true"));
        var client = CreateClient();
        var token = provider.LogoutToken(time.GetUtcNow(), sid: null, "user-1");
        _ = (await LogoutAsync(client, token)).EnsureSuccessStatusCode();
        var later = await SignedInAsync(client, "sid-9");

        var again = await LogoutAsync(client, token);

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.True(await IsAliveAsync(client, later));
    }

    [Fact]
    public async Task Two_Instances_That_Share_The_Stores_Act_As_One()
    {
        Rebuild(("Auth:Oidc:BackChannelLogout", "true"));
        var store = factory.Services.GetRequiredService<ISessionStore>();
        var once = factory.Services.GetRequiredService<IOneTimeIds>();
        using var second = Build(("Auth:Oidc:BackChannelLogout", "true")).WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISessionStore>();
            services.AddSingleton(store);
            services.RemoveAll<IOneTimeIds>();
            services.AddSingleton(once);
        }));
        var first = CreateClient();
        var other = second.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        var session = await SignedInAsync(first, "sid-1");
        var token = provider.LogoutToken(time.GetUtcNow(), "sid-1", sub: null);

        _ = (await LogoutAsync(other, token)).EnsureSuccessStatusCode();

        Assert.False(await IsAliveAsync(first, session));
        Assert.Equal(HttpStatusCode.BadRequest, (await LogoutAsync(first, token)).StatusCode);
    }

    [Fact]
    public async Task Without_The_Setting_There_Is_No_Such_Address()
    {
        var client = CreateClient();
        var session = await SignedInAsync(client, "sid-1");

        var response = await LogoutAsync(client, provider.LogoutToken(time.GetUtcNow(), "sid-1", sub: null));

        Assert.False(response.IsSuccessStatusCode);
        Assert.True(await IsAliveAsync(client, session));
    }

    [Fact]
    public async Task A_Flood_Of_Logout_Calls_Is_Turned_Away()
    {
        Rebuild(("Auth:Oidc:BackChannelLogout", "true"));
        var client = CreateClient();
        for (var i = 0; i < Vinette.Api.Oidc.BackChannelLogout.CallsPerMinute; i++)
        {
            _ = await LogoutAsync(client, "not-a-token");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LogoutAsync(client, "not-a-token")).StatusCode);
    }
}
