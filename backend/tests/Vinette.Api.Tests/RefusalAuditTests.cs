using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

/// <summary>Refusals of security controls in the audit log (VIN-330, ASVS 16.3.2, 16.3.3).</summary>
public sealed class RefusalAuditTests
{
    private const string Address = "alice@vinette.test";
    private static readonly string Password = "pw-" + Guid.NewGuid().ToString("N");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }

        public List<AuditEvent> Refusals()
        {
            lock (Events)
            {
                return [.. Events.Where(e => e.Type is "access.denied" or "request.rejected")];
            }
        }
    }

    private sealed class Authenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private static (WebApplicationFactory<Program> Factory, HttpClient Client, Recorder Recorder) Start()
    {
        var recorder = new Recorder();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAuthenticator>();
            services.AddSingleton<IAuthenticator>(new Authenticator());
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog>(recorder);
        }));
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false }), recorder);
    }

    private static async Task<string> SignInAsync(HttpClient client)
    {
        var response = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token);
        var cookie = response.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(method, url);
        foreach (var (name, value) in headers)
        {
            _ = request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, Token);
    }

    private static (string, string, string, string) Line(AuditEvent e) => (e.Type, e.Outcome, e.Details!["method"], e.Details["route"]);

    [Fact]
    public async Task A_Refusal_Without_A_Session_Is_Recorded_With_The_Route_And_Without_The_Path()
    {
        var (factory, client, recorder) = Start();
        using var owned = factory;

        var response = await SendAsync(client, HttpMethod.Get, "/api/v1/messages/secret-folder-id?word=private", ("Cookie", $"{SessionCookie.Name}=stale-value"));

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
        var e = Assert.Single(recorder.Refusals());
        Assert.Equal(("access.denied", "unauthenticated", "GET", "/api/v1/messages/{id}"), Line(e));
        var text = System.Text.Json.JsonSerializer.Serialize(e);
        Assert.DoesNotContain("secret-folder-id", text, StringComparison.Ordinal);
        Assert.DoesNotContain("private", text, StringComparison.Ordinal);
        Assert.DoesNotContain("stale-value", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Question_Who_Is_Signed_In_Is_Not_A_Refusal()
    {
        var (factory, client, recorder) = Start();
        using var owned = factory;

        var response = await SendAsync(client, HttpMethod.Get, "/api/v1/me");

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(recorder.Refusals());
    }

    [Fact]
    public async Task A_Missing_Csrf_Token_And_A_Foreign_Origin_Are_Recorded_With_Who_Sent_Them()
    {
        var (factory, client, recorder) = Start();
        using var owned = factory;
        var session = await SignInAsync(client);
        var cookie = ("Cookie", $"{SessionCookie.Name}={session}");

        _ = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout", cookie, ("Origin", CsrfClient.Origin));
        _ = await SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout", cookie, ("Origin", "https://attacker.example"));

        var events = recorder.Refusals();
        Assert.Equal(
            [("request.rejected", "csrf", "POST", "/api/v1/auth/logout"), ("request.rejected", "origin", "POST", "/api/v1/auth/logout")],
            events.Select(Line));
        Assert.All(events, e => Assert.Equal(Address, e.Actor));
        Assert.DoesNotContain(session, System.Text.Json.JsonSerializer.Serialize(events), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Repeated_Parameter_Is_Recorded()
    {
        var (factory, client, recorder) = Start();
        using var owned = factory;

        _ = await SendAsync(client, HttpMethod.Get, "/api/v1/search?q=a&q=b");

        var e = Assert.Single(recorder.Refusals());
        Assert.Equal(("request.rejected", "repeated_parameter"), (e.Type, e.Outcome));
    }

    [Fact]
    public async Task A_Flood_Writes_A_Limited_Number_Of_Events()
    {
        var (factory, client, recorder) = Start();
        using var owned = factory;

        for (var i = 0; i < RefusalThrottle.PerSource + 5; i++)
        {
            _ = await SendAsync(client, HttpMethod.Get, "/api/v1/settings");
        }

        Assert.Equal(RefusalThrottle.PerSource, recorder.Refusals().Count);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void The_Throttle_Limits_Each_Source_And_All_Together_And_Counts_What_It_Left_Out()
    {
        var clock = new Clock();
        var throttle = new RefusalThrottle(clock);

        for (var i = 0; i < RefusalThrottle.PerSource; i++)
        {
            Assert.True(throttle.TryTake("a", "csrf", out _));
        }

        Assert.False(throttle.TryTake("a", "csrf", out _));
        Assert.True(throttle.TryTake("a", "origin", out var leftOut)); // another kind has its own count
        Assert.Equal(1, leftOut);

        var taken = RefusalThrottle.PerSource + 1;
        for (var i = 0; i < RefusalThrottle.Total; i++)
        {
            taken += throttle.TryTake("source-" + i, "csrf", out _) ? 1 : 0;
        }

        Assert.Equal(RefusalThrottle.Total, taken);

        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(throttle.TryTake("a", "csrf", out leftOut));
        Assert.Equal(RefusalThrottle.PerSource + 1, leftOut);
    }
}
