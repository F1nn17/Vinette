using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.Tests;

/// <summary>The hardened profile (VIN-305, ADR-0035): a second step for every password sign-in and shorter sessions, off unless the administrator turns it on.</summary>
public sealed class HardeningTests : IDisposable
{
    private const string Address = "alice@vinette.test";
    private const string Password = "alice-password-1";

    private sealed class PasswordAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class FakeGateway : IMailGateway
    {
        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true) =>
            Task.FromResult<TResult>(default!);
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-hardening-" + Guid.NewGuid().ToString("N"));
    private readonly List<WebApplicationFactory<Program>> factories = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> Build(params (string Key, string Value)[] settings)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.UseSetting("Attachments:Path", Path.Combine(directory, "attachments"));
            b.UseSetting("Scheduling:Path", Path.Combine(directory, "scheduled"));
            b.UseSetting("Scheduling:Enabled", "false");
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new PasswordAuthenticator());
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(new FakeGateway());
            });
        });
        factories.Add(factory);
        return factory;
    }

    public void Dispose()
    {
        foreach (var factory in factories)
        {
            factory.Dispose();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed record User(HttpClient Http, string Session)
    {
        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string url, object? body = null)
        {
            var response = await CsrfClient.SendAsync(Http, method, url, Token, body is null ? null : JsonContent.Create(body), Session);
            var text = await response.Content.ReadAsStringAsync(Token);
            return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
        }
    }

    private static async Task<User> SignInAsync(WebApplicationFactory<Program> app)
    {
        var http = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal))[(SessionCookie.Name.Length + 1)..].Split(';')[0];
        return new User(http, session);
    }

    private static string? Code(JsonElement problem) => problem.TryGetProperty("code", out var code) ? code.GetString() : null;

    private static byte[] FromBase32(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var c in text)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }

        return [.. bytes];
    }

    private static async Task EnableAuthenticatorAsync(User user)
    {
        var (begin, setup) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/begin", new { currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, begin);
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);
        var code = Totp.Compute(secret, Totp.StepOf(DateTimeOffset.UtcNow));
        var (status, _) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator", new { ticket = setup.GetProperty("ticket").GetString(), code });
        Assert.Equal(HttpStatusCode.OK, status);
    }

    private static SessionLifetimeOptions Sessions(WebApplicationFactory<Program> app) => app.Services.GetRequiredService<IOptions<SessionLifetimeOptions>>().Value;

    [Fact]
    public async Task Without_The_Profile_Nothing_Changes()
    {
        var app = Build();
        var user = await SignInAsync(app);

        var (me, body) = await user.SendAsync(HttpMethod.Get, "/api/v1/me");

        Assert.Equal(HttpStatusCode.OK, me);
        Assert.False(body.GetProperty("secondFactorRequired").GetBoolean());
        Assert.False(body.GetProperty("secondFactorSetupRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await user.SendAsync(HttpMethod.Get, "/api/v1/settings")).Status);
        var sessions = Sessions(app);
        Assert.Equal(TimeSpan.FromHours(2), sessions.IdleTimeout);
        Assert.Equal(TimeSpan.FromDays(7), sessions.MaxLifetime);
        Assert.Equal(TimeSpan.FromDays(30), sessions.RememberMeLifetime);
    }

    [Fact]
    public async Task With_The_Profile_A_Mailbox_Without_A_Second_Step_Can_Only_Set_One_Up()
    {
        var user = await SignInAsync(Build(("Hardening:Enabled", "true")));

        var (me, body) = await user.SendAsync(HttpMethod.Get, "/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, me);
        Assert.True(body.GetProperty("secondFactorRequired").GetBoolean());
        Assert.True(body.GetProperty("secondFactorSetupRequired").GetBoolean());

        var (blocked, problem) = await user.SendAsync(HttpMethod.Get, "/api/v1/settings");
        Assert.Equal(HttpStatusCode.Forbidden, blocked);
        Assert.Equal("second_factor_setup_required", Code(problem));
        Assert.Equal(HttpStatusCode.Forbidden, (await user.SendAsync(HttpMethod.Get, "/api/v1/folders")).Status);

        // What it needs to set one up, and to leave, is open.
        Assert.Equal(HttpStatusCode.OK, (await user.SendAsync(HttpMethod.Get, "/api/v1/auth/2fa")).Status);
        Assert.Equal(HttpStatusCode.OK, (await user.SendAsync(HttpMethod.Get, "/api/v1/csrf")).Status);
        await EnableAuthenticatorAsync(user);

        // The same session is open as soon as the step exists: no new sign-in is needed.
        Assert.Equal(HttpStatusCode.OK, (await user.SendAsync(HttpMethod.Get, "/api/v1/settings")).Status);
        var (_, after) = await user.SendAsync(HttpMethod.Get, "/api/v1/me");
        Assert.True(after.GetProperty("secondFactorRequired").GetBoolean());
        Assert.False(after.GetProperty("secondFactorSetupRequired").GetBoolean());
    }

    [Fact]
    public async Task With_The_Profile_The_Last_Second_Step_Cannot_Be_Turned_Off()
    {
        var user = await SignInAsync(Build(("Hardening:Enabled", "true")));
        await EnableAuthenticatorAsync(user);

        var (status, problem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/remove", new { currentPassword = Password });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("second_factor_required", Code(problem));
        var (_, kept) = await user.SendAsync(HttpMethod.Get, "/api/v1/auth/2fa");
        Assert.True(kept.GetProperty("authenticatorEnabled").GetBoolean());
    }

    [Fact]
    public async Task Without_The_Profile_The_Authenticator_Can_Still_Be_Turned_Off()
    {
        var user = await SignInAsync(Build());
        await EnableAuthenticatorAsync(user);

        var (status, _) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/remove", new { currentPassword = Password });

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public void The_Profile_Shortens_The_Sessions_And_The_Remembered_One_Too()
    {
        var sessions = Sessions(Build(("Hardening:Enabled", "true")));

        Assert.Equal(TimeSpan.FromMinutes(30), sessions.IdleTimeout);
        Assert.Equal(TimeSpan.FromHours(12), sessions.MaxLifetime);
        Assert.Equal(TimeSpan.FromHours(12), sessions.RememberMeLifetime);
    }

    [Fact]
    public void A_Stricter_Session_Setting_Stays_And_The_Limits_Of_The_Profile_Can_Be_Set()
    {
        var stricter = Sessions(Build(("Hardening:Enabled", "true"), ("Session:IdleTimeout", "00:10:00"), ("Session:MaxLifetime", "04:00:00")));
        Assert.Equal(TimeSpan.FromMinutes(10), stricter.IdleTimeout);
        Assert.Equal(TimeSpan.FromHours(4), stricter.MaxLifetime);
        Assert.Equal(TimeSpan.FromHours(4), stricter.RememberMeLifetime);

        var custom = Sessions(Build(("Hardening:Enabled", "true"), ("Hardening:IdleTimeout", "00:15:00"), ("Hardening:MaxLifetime", "08:00:00")));
        Assert.Equal(TimeSpan.FromMinutes(15), custom.IdleTimeout);
        Assert.Equal(TimeSpan.FromHours(8), custom.MaxLifetime);
    }

    [Fact]
    public void The_Profile_Cannot_Be_On_Where_The_Second_Step_Is_Off()
    {
        var app = Build(("Hardening:Enabled", "true"), ("TwoFactor:Enabled", "false"));

        var failure = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("Hardening:Enabled needs TwoFactor:Enabled", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Profile_Rejects_Limits_That_Make_No_Sense()
    {
        var app = Build(("Hardening:Enabled", "true"), ("Hardening:IdleTimeout", "02:00:00"), ("Hardening:MaxLifetime", "01:00:00"));

        var failure = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("MaxLifetime must not be shorter than IdleTimeout", failure.ToString(), StringComparison.Ordinal);
    }
}
