using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>Changing the password of the mailbox (VIN-208, ADR-0022): the endpoint through the real application, and the call to the administrator's service.</summary>
public sealed class PasswordChangeTests : IDisposable
{
    private const string Password = "old-password-1";
    private const string NewPassword = "a-much-better-password";

    // Built, not written out: a literal that looks like a key is what a secret scanner is for.
    private static readonly string ServiceSecret = new('s', 20);

    private sealed class PasswordAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password is Password or NewPassword ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class FakeChanger(bool enabled = true) : IPasswordChanger
    {
        public PasswordChangeOutcome Outcome { get; set; } = PasswordChangeOutcome.Changed;

        public List<(string User, string Old, string New)> Calls { get; } = [];

        public bool Enabled => enabled;

        public Task<PasswordChangeOutcome> ChangeAsync(string mailbox, string oldPassword, string newPassword, CancellationToken cancellationToken)
        {
            Calls.Add((mailbox, oldPassword, newPassword));
            return Task.FromResult(Outcome);
        }
    }

    private sealed class FakeGateway : IMailGateway
    {
        public List<string> Released { get; } = [];

        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken)
        {
            Released.Add(sessionId);
            return Task.CompletedTask;
        }

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true) =>
            Task.FromResult<TResult>(default!);
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-password-" + Guid.NewGuid().ToString("N"));
    private readonly FakeChanger changer = new();
    private readonly FakeGateway gateway = new();
    private readonly WebApplicationFactory<Program> factory;

    public PasswordChangeTests() => factory = Build(changer);

    private WebApplicationFactory<Program> Build(IPasswordChanger service) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Attachments:Path", directory);
            b.UseSetting("Scheduling:Path", Path.Combine(directory, "scheduled"));
            b.UseSetting("Scheduling:Enabled", "false");
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new PasswordAuthenticator());
                services.RemoveAll<IPasswordChanger>();
                services.AddSingleton(service);
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(gateway);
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

    private static string SessionOf(HttpResponseMessage login) =>
        login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal))[(SessionCookie.Name.Length + 1)..].Split(';')[0];

    private static async Task<(HttpClient Http, string Session)> SignInAsync(WebApplicationFactory<Program> app)
    {
        var http = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = "alice@vinette.test", password = Password, rememberMe = false }, Token);
        return (http, SessionOf(login));
    }

    private static Task<HttpResponseMessage> ChangeAsync((HttpClient Http, string Session) user, string current, string next) =>
        CsrfClient.SendAsync(user.Http, HttpMethod.Post, "/api/v1/auth/password", Token, JsonContent.Create(new { currentPassword = current, newPassword = next }), user.Session);

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString();

    private static async Task<HttpStatusCode> MeAsync((HttpClient Http, string Session) user, string session) =>
        (await CsrfClient.SendAsync(user.Http, HttpMethod.Get, "/api/v1/me", Token, null, session)).StatusCode;

    [Fact]
    public async Task A_Change_Ends_The_Old_Sessions_And_Gives_This_Browser_A_New_One_With_The_New_Password()
    {
        var phone = await SignInAsync(factory);
        var laptop = await SignInAsync(factory);

        var response = await ChangeAsync(laptop, Password, NewPassword);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var call = Assert.Single(changer.Calls);
        Assert.Equal(("alice@vinette.test", Password, NewPassword), call);
        var fresh = SessionOf(response);
        Assert.NotEqual(laptop.Session, fresh);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(laptop, fresh));
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(laptop, laptop.Session));
        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(phone, phone.Session));
        Assert.Contains(laptop.Session, gateway.Released);
        Assert.Contains(phone.Session, gateway.Released);
    }

    [Fact]
    public async Task A_Change_Withdraws_The_Trusted_Browsers_And_Trusts_This_One_Anew()
    {
        _ = await SignInAsync(factory); // the phone
        var laptop = await SignInAsync(factory);
        var store = factory.Services.GetRequiredService<ITrustedDeviceStore>();
        var before = await store.GetAsync("alice@vinette.test", Token);
        Assert.Equal(2, before.Count);

        var response = await ChangeAsync(laptop, Password, NewPassword);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var after = Assert.Single(await store.GetAsync("alice@vinette.test", Token));
        Assert.DoesNotContain(before, d => d.Hash == after.Hash);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(TrustedDevices.CookieName + "=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Wrong_Current_Password_Is_Refused_Counted_And_Never_Reaches_The_Service()
    {
        var user = await SignInAsync(factory);

        var response = await ChangeAsync(user, "not-the-password", NewPassword);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("wrong_password", await CodeOf(response));
        Assert.Empty(changer.Calls);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(user, user.Session)); // the session stands
    }

    [Fact]
    public async Task Guessing_The_Current_Password_Is_Stopped_Like_Guessing_At_Sign_In()
    {
        var user = await SignInAsync(factory);
        HttpResponseMessage last = null!;
        for (var i = 0; i < 12; i++)
        {
            last = await ChangeAsync(user, "guess-" + i, NewPassword);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.Empty(changer.Calls);
    }

    [Theory]
    [InlineData("short")]
    [InlineData(Password)]
    [InlineData("with a\ttab in it-password")]
    public async Task A_New_Password_That_Is_Too_Weak_For_Vinette_Itself_Is_Not_Sent_On(string next)
    {
        var user = await SignInAsync(factory);

        var response = await ChangeAsync(user, Password, next);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("password_too_weak", await CodeOf(response));
        Assert.Empty(changer.Calls);
    }

    [Theory]
    [InlineData(PasswordChangeOutcome.Refused, HttpStatusCode.UnprocessableEntity, "password_refused")]
    [InlineData(PasswordChangeOutcome.Unavailable, HttpStatusCode.ServiceUnavailable, "password_change_unavailable")]
    [InlineData(PasswordChangeOutcome.WrongPassword, HttpStatusCode.BadRequest, "wrong_password")]
    public async Task When_The_Service_Does_Not_Change_It_Nothing_Ends_And_The_Answer_Says_Why(PasswordChangeOutcome outcome, HttpStatusCode status, string code)
    {
        changer.Outcome = outcome;
        var user = await SignInAsync(factory);

        var response = await ChangeAsync(user, Password, NewPassword);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await CodeOf(response));
        Assert.Equal(HttpStatusCode.OK, await MeAsync(user, user.Session));
        Assert.Empty(gateway.Released);
    }

    [Fact]
    public async Task Where_It_Is_Not_Set_Up_There_Is_No_Such_Thing_And_The_Page_Is_Not_Told_To_Offer_It()
    {
        using var off = Build(new FakeChanger(enabled: false));
        var user = await SignInAsync(off);

        var response = await ChangeAsync(user, Password, NewPassword);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("password_change_disabled", await CodeOf(response));
        var me = await CsrfClient.SendAsync(user.Http, HttpMethod.Get, "/api/v1/me", Token, null, user.Session);
        Assert.False(JsonElement.Parse(await me.Content.ReadAsStringAsync(Token)).GetProperty("canChangePassword").GetBoolean());
    }

    [Fact]
    public async Task The_Page_Is_Told_To_Offer_It_When_It_Is_Set_Up()
    {
        var user = await SignInAsync(factory);

        var me = await CsrfClient.SendAsync(user.Http, HttpMethod.Get, "/api/v1/me", Token, null, user.Session);

        Assert.True(JsonElement.Parse(await me.Content.ReadAsStringAsync(Token)).GetProperty("canChangePassword").GetBoolean());
    }

    [Fact]
    public async Task Changing_Needs_A_Session()
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/password", Token, JsonContent.Create(new { currentPassword = Password, newPassword = NewPassword }), null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- the call to the administrator's service ----

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        public HttpRequestMessage? Seen { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await answer(request, cancellationToken);
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpPasswordChanger Service(Handler handler) =>
        new(new Clients(handler), Options.Create(new PasswordChangeOptions { Enabled = true, Url = "https://pw.example/change", Secret = ServiceSecret, Timeout = TimeSpan.FromSeconds(2) }), NullLogger<HttpPasswordChanger>.Instance);

    private static HttpResponseMessage Answer(HttpStatusCode status, string? json = null) =>
        new(status) { Content = json is null ? null : new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_Service_Gets_The_User_Both_Passwords_And_The_Secret_And_2xx_Means_Changed()
    {
        var handler = new Handler((_, _) => Task.FromResult(Answer(HttpStatusCode.NoContent)));

        var outcome = await Service(handler).ChangeAsync("alice@vinette.test", "o\"ld", "n\\ew", Token);

        Assert.Equal(PasswordChangeOutcome.Changed, outcome);
        Assert.Equal(HttpMethod.Post, handler.Seen!.Method);
        Assert.Equal("Bearer", handler.Seen.Headers.Authorization!.Scheme);
        Assert.Equal(ServiceSecret, handler.Seen.Headers.Authorization.Parameter);
        var body = JsonElement.Parse(handler.Body!);
        Assert.Equal("alice@vinette.test", body.GetProperty("user").GetString());
        Assert.Equal("o\"ld", body.GetProperty("oldPassword").GetString());
        Assert.Equal("n\\ew", body.GetProperty("newPassword").GetString());
    }

    [Theory]
    [InlineData(400, "{\"code\":\"wrong_password\"}", PasswordChangeOutcome.WrongPassword)]
    [InlineData(422, "{\"code\":\"weak\"}", PasswordChangeOutcome.Refused)]
    [InlineData(400, "not json at all", PasswordChangeOutcome.Refused)]
    [InlineData(409, null, PasswordChangeOutcome.Refused)]
    [InlineData(401, null, PasswordChangeOutcome.Unavailable)]
    [InlineData(403, "{\"code\":\"wrong_password\"}", PasswordChangeOutcome.Unavailable)]
    [InlineData(404, null, PasswordChangeOutcome.Unavailable)]
    [InlineData(429, null, PasswordChangeOutcome.Unavailable)]
    [InlineData(500, null, PasswordChangeOutcome.Unavailable)]
    [InlineData(302, null, PasswordChangeOutcome.Unavailable)]
    public async Task Each_Answer_Of_The_Service_Means_One_Thing(int status, string? json, PasswordChangeOutcome expected)
    {
        var handler = new Handler((_, _) => Task.FromResult(Answer((HttpStatusCode)status, json)));

        Assert.Equal(expected, await Service(handler).ChangeAsync("a@vinette.test", "o", "n", Token));
    }

    [Fact]
    public async Task A_Service_That_Does_Not_Answer_Or_Is_Not_Reached_Is_Unavailable_Not_An_Error()
    {
        var slow = new Handler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return Answer(HttpStatusCode.NoContent);
        });
        var broken = new Handler((_, _) => throw new HttpRequestException("connection refused"));

        Assert.Equal(PasswordChangeOutcome.Unavailable, await Service(slow).ChangeAsync("a@vinette.test", "o", "n", Token));
        Assert.Equal(PasswordChangeOutcome.Unavailable, await Service(broken).ChangeAsync("a@vinette.test", "o", "n", Token));
    }

    [Theory]
    [InlineData("https://pw.example/change", "ssssssssssssssss", true)]
    [InlineData("http://127.0.0.1:9000/change", "ssssssssssssssss", true)]
    [InlineData("http://localhost:9000/change", "ssssssssssssssss", true)]
    [InlineData("http://pw.example/change", "ssssssssssssssss", false)]
    [InlineData("ftp://pw.example/change", "ssssssssssssssss", false)]
    [InlineData("not a url", "ssssssssssssssss", false)]
    [InlineData(null, "ssssssssssssssss", false)]
    [InlineData("https://pw.example/change", "short", false)]
    [InlineData("https://pw.example/change", null, false)]
    public void The_Settings_Need_A_Safe_Address_And_A_Secret_Only_When_The_Feature_Is_On(string? url, string? secret, bool valid)
    {
        var options = new PasswordChangeOptions { Enabled = true, Url = url, Secret = secret };

        Assert.Equal(valid, !options.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(options)).Any());
        Assert.Empty(new PasswordChangeOptions { Enabled = false, Url = url, Secret = secret }.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(options)));
    }
}
