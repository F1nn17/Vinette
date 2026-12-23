using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// Sessions that hold a password the mailbox no longer has, and signing out everywhere. A copy of a "stay signed in" cookie must not outlive the
/// change of the mailbox password, and a lost device must be cut off in one step.
/// </summary>
public sealed class SessionEndingTests : IDisposable
{
    private sealed class ChangingPasswordAuthenticator : IAuthenticator
    {
        public string Current { get; set; } = "old";

        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Current ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class RecordingGateway : IMailGateway
    {
        public List<string> Released { get; } = [];

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true) =>
            throw new NotSupportedException();

        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken)
        {
            lock (Released)
            {
                Released.Add(sessionId);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAudit : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }
    }

    private readonly RecordingAudit audit = new();
    private readonly ChangingPasswordAuthenticator authenticator = new();
    private readonly RecordingGateway gateway = new();
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-ending-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> factory;

    public SessionEndingTests() =>
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Scheduling:Enabled", "false");
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(authenticator);
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(gateway);
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
            });
        });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        factory.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private async Task<string> SignInAsync(string address, string password)
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address, password, rememberMe = true }, Token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
    }

    private async Task<HttpStatusCode> MeAsync(string session)
    {
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me");
        request.Headers.Add("Cookie", $"{SessionCookie.Name}={session}");
        return (await http.SendAsync(request, Token)).StatusCode;
    }

    [Fact]
    public async Task Signing_In_With_A_New_Password_Ends_The_Sessions_That_Hold_The_Old_One()
    {
        var stolen = await SignInAsync("alice@vinette.test", "old"); // the copy of the cookie
        authenticator.Current = "new"; // the mailbox password was changed
        var mine = await SignInAsync("alice@vinette.test", "new");

        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(stolen));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(mine));
        Assert.Contains(stolen, gateway.Released); // and its mail connection is let go
        Assert.DoesNotContain(mine, gateway.Released);
    }

    [Fact]
    public async Task Signing_In_Again_With_The_Same_Password_Leaves_The_Other_Devices_Alone_And_Other_Mailboxes_Too()
    {
        var phone = await SignInAsync("alice@vinette.test", "old");
        var bob = await SignInAsync("bob@vinette.test", "old");
        var laptop = await SignInAsync("alice@vinette.test", "old");

        Assert.Equal(HttpStatusCode.OK, await MeAsync(phone));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(laptop));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(bob));
        Assert.Empty(gateway.Released);
    }

    [Fact]
    public async Task Signing_Out_Everywhere_Ends_Every_Session_Of_The_Mailbox_And_Only_That_Mailbox()
    {
        var phone = await SignInAsync("alice@vinette.test", "old");
        var laptop = await SignInAsync("alice@vinette.test", "old");
        var bob = await SignInAsync("bob@vinette.test", "old");

        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var response = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/logout-all", Token, null, phone);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(phone));
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(laptop));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(bob));
        Assert.Contains(phone, gateway.Released);
        Assert.Contains(laptop, gateway.Released);
        Assert.DoesNotContain(bob, gateway.Released);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith($"{SessionCookie.Name}=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Signing_Out_Everywhere_Needs_A_Session()
    {
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var response = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/logout-all", Token, null, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private async Task<HttpResponseMessage> OtherSessionsAsync(string? session, object body)
    {
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        return await CsrfClient.PostJsonAsync(http, "/api/v1/auth/other-sessions", body, Token, session);
    }

    [Fact]
    public async Task Ending_The_Other_Sessions_Keeps_The_Current_One_And_Other_Mailboxes_And_Is_Recorded()
    {
        var phone = await SignInAsync("alice@vinette.test", "old");
        var laptop = await SignInAsync("alice@vinette.test", "old");
        var bob = await SignInAsync("bob@vinette.test", "old");

        var response = await OtherSessionsAsync(phone, new { end = true, after = "authenticatorOn" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Token)).GetProperty("ended").GetInt32());
        Assert.Equal(HttpStatusCode.OK, await MeAsync(phone));
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(laptop));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(bob));
        Assert.Contains(laptop, gateway.Released);
        Assert.DoesNotContain(phone, gateway.Released);
        var recorded = Assert.Single(audit.Events, e => e.Type == "auth.other_sessions");
        Assert.Equal("ended", recorded.Outcome);
        Assert.Equal("alice@vinette.test", recorded.Actor);
        Assert.Equal("authenticatorOn", recorded.Details!["after"]);
        Assert.Equal("1", recorded.Details["sessionsEnded"]);
    }

    [Fact]
    public async Task Keeping_The_Other_Sessions_Ends_Nothing_And_Is_Recorded()
    {
        var phone = await SignInAsync("alice@vinette.test", "old");
        var laptop = await SignInAsync("alice@vinette.test", "old");

        var response = await OtherSessionsAsync(phone, new { end = false, after = "recoveryCodes" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(laptop));
        Assert.Empty(gateway.Released);
        var recorded = Assert.Single(audit.Events, e => e.Type == "auth.other_sessions");
        Assert.Equal("kept", recorded.Outcome);
        Assert.Equal("recoveryCodes", recorded.Details!["after"]);
    }

    [Theory]
    [InlineData("password-changed")]
    [InlineData("")]
    [InlineData("authenticatorOn\r\nX-Injected: 1")]
    public async Task The_Reason_Of_Ending_The_Other_Sessions_Is_One_Of_The_Known_Words(string after)
    {
        var phone = await SignInAsync("alice@vinette.test", "old");
        var laptop = await SignInAsync("alice@vinette.test", "old");

        var response = await OtherSessionsAsync(phone, new { end = true, after });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(laptop));
        Assert.DoesNotContain(audit.Events, e => e.Type == "auth.other_sessions");
    }

    [Fact]
    public async Task Ending_The_Other_Sessions_Needs_A_Session()
    {
        var response = await OtherSessionsAsync(null, new { end = true, after = "authenticatorOn" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
