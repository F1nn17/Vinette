using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;
using Vinette.Core.Sessions;

namespace Vinette.Api.Tests;

/// <summary>The list of one's own sessions and ending one (VIN-331, ASVS 7.5.2).</summary>
public sealed class OwnSessionsTests
{
    private const string FirefoxOnWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0";
    private const string SafariOnPhone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

    private static readonly string Password = "pw-" + Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Authenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
    }

    private static (WebApplicationFactory<Program> Factory, HttpClient Client) Start()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAuthenticator>();
            services.AddSingleton<IAuthenticator>(new Authenticator());
        }));
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false }));
    }

    private static async Task<string> SignInAsync(HttpClient client, string address, string userAgent)
    {
        var response = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address, password = Password, rememberMe = false }, Token, extraHeaders: new Dictionary<string, string> { ["User-Agent"] = userAgent });
        var cookie = response.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
    }

    private static async Task<(string Text, JsonElement[] Items)> ListAsync(HttpClient client, string session)
    {
        var response = await CsrfClient.SendAsync(client, HttpMethod.Get, "/api/v1/auth/sessions", Token, sessionId: session);
        _ = response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(Token);
        return (text, [.. JsonElement.Parse(text).GetProperty("items").EnumerateArray()]);
    }

    private static async Task<HttpStatusCode> EndAsync(HttpClient client, string session, string id) =>
        (await CsrfClient.SendAsync(client, HttpMethod.Delete, "/api/v1/auth/sessions/" + id, Token, sessionId: session)).StatusCode;

    private static async Task<bool> IsAliveAsync(HttpClient client, string session) =>
        (await CsrfClient.SendAsync(client, HttpMethod.Get, "/api/v1/me", Token, sessionId: session)).IsSuccessStatusCode;

    [Fact]
    public async Task The_List_Shows_The_Devices_Of_This_Mailbox_Only_And_Nothing_Secret()
    {
        var (factory, client) = Start();
        using var owned = factory;
        var here = await SignInAsync(client, "alice@vinette.test", FirefoxOnWindows);
        var phone = await SignInAsync(client, "alice@vinette.test", SafariOnPhone);
        _ = await SignInAsync(client, "bob@vinette.test", FirefoxOnWindows);

        var (text, items) = await ListAsync(client, here);

        Assert.Equal(
            [("Firefox", "Windows", true), ("Safari", "iOS", false)],
            items.Select(i => (i.GetProperty("browser").GetString()!, i.GetProperty("system").GetString()!, i.GetProperty("current").GetBoolean())));
        Assert.DoesNotContain(here, text, StringComparison.Ordinal);
        Assert.DoesNotContain(phone, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Mozilla", text, StringComparison.Ordinal);
        Assert.DoesNotContain("clientIp", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ending_A_Session_Signs_That_Device_Out_And_Leaves_The_Others()
    {
        var (factory, client) = Start();
        using var owned = factory;
        var here = await SignInAsync(client, "alice@vinette.test", FirefoxOnWindows);
        var phone = await SignInAsync(client, "alice@vinette.test", SafariOnPhone);
        var other = (await ListAsync(client, here)).Items[1].GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.NoContent, await EndAsync(client, here, other));

        Assert.False(await IsAliveAsync(client, phone));
        Assert.True(await IsAliveAsync(client, here));
        Assert.Equal(HttpStatusCode.NotFound, await EndAsync(client, here, other));
    }

    [Fact]
    public async Task The_Current_Session_And_Another_Mailbox_S_Session_Cannot_Be_Ended_Here()
    {
        var (factory, client) = Start();
        using var owned = factory;
        var alice = await SignInAsync(client, "alice@vinette.test", FirefoxOnWindows);
        var bob = await SignInAsync(client, "bob@vinette.test", FirefoxOnWindows);
        var mine = (await ListAsync(client, alice)).Items[0].GetProperty("id").GetString()!;
        var bobs = (await ListAsync(client, bob)).Items[0].GetProperty("id").GetString()!;

        Assert.Equal(HttpStatusCode.BadRequest, await EndAsync(client, alice, mine));
        Assert.Equal(HttpStatusCode.NotFound, await EndAsync(client, alice, bobs));
        Assert.True(await IsAliveAsync(client, bob));
        Assert.True(await IsAliveAsync(client, alice));
    }

    [Theory]
    [InlineData(FirefoxOnWindows, "Firefox", "Windows")]
    [InlineData(SafariOnPhone, "Safari", "iOS")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36 Edg/140.0", "Edge", "macOS")]
    [InlineData("Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Mobile Safari/537.36", "Chrome", "Android")]
    [InlineData("curl/8.0", null, null)]
    public void The_Device_Is_A_Short_Name_From_A_Fixed_List(string userAgent, string? browser, string? system) =>
        Assert.Equal(new SessionDevice(browser, system), SessionDevice.FromUserAgent(userAgent));
}
