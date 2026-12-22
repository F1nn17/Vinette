using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// The endpoints of the tokens for scripts and their webhooks (VIN-234, ADR-0030) through the real application, without Docker: who may manage tokens, what is
/// refused and with which code, and that the list never carries a secret. How a token reads the mailbox is in <see cref="AppTokenApiTests"/>, against a real Dovecot.
/// </summary>
public sealed class TokenEndpointsTests : IDisposable
{
    private const string Password = "pw";
    private const string Address = "alice@vinette.test";

    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class FakeOutgoing : IOutgoingMail
    {
        public List<OutgoingMessage> Sent { get; } = [];

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            var envelope = new OutgoingEnvelope(message.From.Address, [.. message.To.Select(a => a.Address)]);
            return Task.FromResult(new SendOutcome(new ComposedMessage(new byte[] { 1 }, envelope, "sent-1@vinette.test"), SentCopyOutcome.NoSentFolder, null));
        }
    }

    private sealed class QuietGateway : IMailGateway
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

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-token-endpoints-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutgoing outgoing = new();
    private readonly QuietGateway gateway = new();
    private readonly List<WebApplicationFactory<Program>> factories = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        factories.ForEach(f => f.Dispose());
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed record User(HttpClient Http, string Session);

    private async Task<User> SignInAsync(bool tokens = true, bool webhooks = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", directory);
            b.UseSetting("AppTokens:Enabled", tokens ? "true" : "false");
            b.UseSetting("AppTokens:MaxPerMailbox", "2");
            b.UseSetting("Webhooks:Enabled", webhooks ? "true" : "false");
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new AnyoneAuthenticator());
                services.RemoveAll<IOutgoingMail>();
                services.AddSingleton<IOutgoingMail>(outgoing);
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(gateway);
            });
        });
        factories.Add(factory);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(User user, HttpMethod method, string url, object? body = null)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static string Code(JsonElement body) => body.GetProperty("code").GetString()!;

    private static Task<(HttpStatusCode Status, JsonElement Body)> CreateAsync(User user, string name = "backup", string scope = "read", string password = Password, int? days = null) =>
        CallAsync(user, HttpMethod.Post, "/api/v1/tokens", new { name, scope, expiresInDays = days, password });

    [Fact]
    public async Task Where_Tokens_Are_Not_Set_Up_Every_Call_Is_404()
    {
        var user = await SignInAsync(tokens: false);

        foreach (var (method, url) in new[] { (HttpMethod.Get, "/api/v1/tokens"), (HttpMethod.Delete, "/api/v1/tokens/abc"), (HttpMethod.Delete, "/api/v1/tokens/abc/webhook") })
        {
            var (status, body) = await CallAsync(user, method, url);
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("app_tokens_disabled", Code(body));
        }

        var (created, createdBody) = await CreateAsync(user);
        Assert.Equal(HttpStatusCode.NotFound, created);
        Assert.Equal("app_tokens_disabled", Code(createdBody));
    }

    [Fact]
    public async Task A_Token_Is_Shown_Once_The_List_Has_No_Secret_And_The_Owner_Gets_A_Notice()
    {
        var user = await SignInAsync();

        var (status, body) = await CreateAsync(user, name: "  nightly copy  ", scope: "send", days: 30);

        Assert.Equal(HttpStatusCode.Created, status);
        var secret = body.GetProperty("token").GetString()!;
        Assert.NotEmpty(secret);
        Assert.Equal("nightly copy", body.GetProperty("item").GetProperty("name").GetString());
        Assert.Equal("send", body.GetProperty("item").GetProperty("scope").GetString());

        var (listStatus, list) = await CallAsync(user, HttpMethod.Get, "/api/v1/tokens");
        Assert.Equal(HttpStatusCode.OK, listStatus);
        Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.True(list.GetProperty("webhooksEnabled").GetBoolean());
        Assert.True(list.GetProperty("maxLifetimeDays").GetInt32() > 0);
        Assert.DoesNotContain(secret, list.GetRawText(), StringComparison.Ordinal);

        var notice = Assert.Single(outgoing.Sent);
        Assert.DoesNotContain(secret, notice.Text ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Token_Needs_A_Name_A_Scope_A_Sensible_Lifetime_And_The_Password()
    {
        var user = await SignInAsync();

        foreach (var (name, scope, days) in new (string, string, int?)[] { ("", "read", null), (new string('x', 61), "read", null), ("ctl\u0007", "read", null), ("ok", "root", null), ("ok", "read", 0), ("ok", "read", 100000) })
        {
            var (status, body) = await CreateAsync(user, name, scope, days: days);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("validation_failed", Code(body));
        }

        var (noPassword, noPasswordBody) = await CreateAsync(user, password: "");
        Assert.Equal(HttpStatusCode.BadRequest, noPassword);
        Assert.Equal("validation_failed", Code(noPasswordBody));

        var (wrong, wrongBody) = await CreateAsync(user, password: "not-it");
        Assert.Equal(HttpStatusCode.BadRequest, wrong);
        Assert.Equal("wrong_password", Code(wrongBody));

        Assert.Empty((await CallAsync(user, HttpMethod.Get, "/api/v1/tokens")).Body.GetProperty("items").EnumerateArray());
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task Guessing_The_Password_For_A_Token_Is_Slowed_Down()
    {
        var user = await SignInAsync();
        HttpStatusCode last = default;

        for (var i = 0; i < 40 && last != HttpStatusCode.TooManyRequests; i++)
        {
            (last, _) = await CreateAsync(user, password: "guess-" + i);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task Tokens_Are_Limited_Per_Mailbox_And_A_Revoked_One_Frees_A_Place()
    {
        var user = await SignInAsync();
        var first = (await CreateAsync(user, "one")).Body.GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(user, "two")).Status);

        var (full, fullBody) = await CreateAsync(user, "three");
        Assert.Equal(HttpStatusCode.Conflict, full);
        Assert.Equal("too_many_tokens", Code(fullBody));

        var (revoked, _) = await CallAsync(user, HttpMethod.Delete, "/api/v1/tokens/" + first);
        Assert.Equal(HttpStatusCode.NoContent, revoked);
        Assert.Single(gateway.Released);

        var (again, againBody) = await CallAsync(user, HttpMethod.Delete, "/api/v1/tokens/" + first);
        Assert.Equal(HttpStatusCode.NotFound, again);
        Assert.Equal("not_found", Code(againBody));

        Assert.Equal(HttpStatusCode.Created, (await CreateAsync(user, "three")).Status);
    }

    [Fact]
    public async Task A_Webhook_Is_Set_With_A_Secret_That_Is_Shown_Once_And_Then_Removed()
    {
        var user = await SignInAsync();
        var id = (await CreateAsync(user)).Body.GetProperty("item").GetProperty("id").GetString()!;

        var (set, body) = await CallAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/vinette", includeSender = true, includeSubject = false });
        Assert.Equal(HttpStatusCode.OK, set);
        var secret = body.GetProperty("secret").GetString()!;
        Assert.Equal(64, secret.Length);
        Assert.Equal("https://hooks.example.org/vinette", body.GetProperty("item").GetProperty("webhook").GetProperty("url").GetString());
        Assert.True(body.GetProperty("item").GetProperty("webhook").GetProperty("includeSender").GetBoolean());
        Assert.Equal(2, outgoing.Sent.Count);

        var (list, listBody) = await CallAsync(user, HttpMethod.Get, "/api/v1/tokens");
        Assert.Equal(HttpStatusCode.OK, list);
        Assert.DoesNotContain(secret, listBody.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("https://hooks.example.org/vinette", listBody.GetProperty("items")[0].GetProperty("webhook").GetProperty("url").GetString());

        var (removed, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/tokens/{id}/webhook");
        Assert.Equal(HttpStatusCode.NoContent, removed);
        var (after, afterBody) = await CallAsync(user, HttpMethod.Get, "/api/v1/tokens");
        Assert.Equal(HttpStatusCode.OK, after);
        Assert.Equal(JsonValueKind.Null, afterBody.GetProperty("items")[0].GetProperty("webhook").ValueKind);
    }

    [Fact]
    public async Task A_Webhook_Address_That_Is_Not_Public_Https_Is_Refused_And_An_Unknown_Token_Is_Not_Found()
    {
        var user = await SignInAsync();
        var id = (await CreateAsync(user)).Body.GetProperty("item").GetProperty("id").GetString()!;

        foreach (var url in new[] { "http://hooks.example.org/x", "https://127.0.0.1/x", "https://localhost/x", "ftp://example.org/x", "not a url", "" })
        {
            var (status, body) = await CallAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url, includeSender = false, includeSubject = false });
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("webhook_address_refused", Code(body));
        }

        var (unknown, unknownBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/tokens/nope/webhook", new { url = "https://hooks.example.org/x", includeSender = false, includeSubject = false });
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal("not_found", Code(unknownBody));

        var (unknownRemove, unknownRemoveBody) = await CallAsync(user, HttpMethod.Delete, "/api/v1/tokens/nope/webhook");
        Assert.Equal(HttpStatusCode.NotFound, unknownRemove);
        Assert.Equal("not_found", Code(unknownRemoveBody));
    }

    [Fact]
    public async Task Where_Webhooks_Are_Not_Set_Up_Setting_One_Is_404_And_The_List_Says_So()
    {
        var user = await SignInAsync(webhooks: false);
        var id = (await CreateAsync(user)).Body.GetProperty("item").GetProperty("id").GetString()!;

        var (status, body) = await CallAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/x", includeSender = false, includeSubject = false });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("webhooks_disabled", Code(body));

        Assert.False((await CallAsync(user, HttpMethod.Get, "/api/v1/tokens")).Body.GetProperty("webhooksEnabled").GetBoolean());
    }
}
