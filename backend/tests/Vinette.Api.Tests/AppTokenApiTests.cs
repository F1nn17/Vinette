using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Api.Tokens;
using Vinette.Core.Mail;
using Vinette.Core.Tokens;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>App tokens and webhooks (VIN-234), through the real application against a real Dovecot: what a token may do, what it may not, and how it ends.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class AppTokenApiTests(DovecotFixture dovecot) : IDisposable
{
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

    /// <summary>The service of the administrator, standing in: it changes the password in the real Dovecot, as the real one would.</summary>
    private sealed class DovecotPasswordChanger(DovecotFixture dovecot) : IPasswordChanger
    {
        public bool Enabled => true;

        public async Task<PasswordChangeOutcome> ChangeAsync(string mailbox, string oldPassword, string newPassword, CancellationToken cancellationToken)
        {
            await dovecot.ChangePasswordAsync(new MailAccount(mailbox, oldPassword), newPassword, cancellationToken);
            return PasswordChangeOutcome.Changed;
        }
    }

    private sealed class FakeSender : IWebhookSender
    {
        public bool Succeed { get; set; } = true;

        public List<(Uri Address, string Body, IReadOnlyDictionary<string, string> Headers)> Calls { get; } = [];

        /// <summary>Runs before the answer, for a test that makes one address hang.</summary>
        public Func<Uri, CancellationToken, Task>? Before { get; set; }

        public async Task<bool> SendAsync(Uri address, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add((address, body, headers));
            }

            if (Before is { } before)
            {
                await before(address, cancellationToken);
            }

            return Succeed;
        }
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-tokens-api-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutgoing outgoing = new();
    private readonly FakeSender sender = new();

    private WebApplicationFactory<Program> Factory => field ??= new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
        b.UseSetting("Settings:Path", directory);
        b.UseSetting("AppTokens:Enabled", "true");
        b.UseSetting("AppTokens:MaxPerMailbox", "3");
        b.UseSetting("AppTokens:MaxFailuresPerMinutePerIp", "6");
        b.UseSetting("Webhooks:Enabled", "true");
        b.UseSetting("Webhooks:MaxAttempts", "1");
        b.UseSetting("Webhooks:DisableAfterFailures", "2");
        b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOutgoingMail>();
            services.AddSingleton<IOutgoingMail>(outgoing);
            services.RemoveAll<IPasswordChanger>();
            services.AddSingleton<IPasswordChanger>(new DovecotPasswordChanger(dovecot));
            services.RemoveAll<IWebhookSender>();
            services.AddSingleton<IWebhookSender>(sender);
        });
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Factory.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed record User(HttpClient Http, string Session, string Address, string Password);

    private async Task<User> SignInAsync(params string[] fixtures)
    {
        var account = await dovecot.CreateAccountAsync("tok" + Guid.NewGuid().ToString("N")[..10], Token);
        foreach (var fixture in fixtures)
        {
            await dovecot.SaveFixtureAsync(account, "INBOX", fixture, Token);
        }

        var http = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..], account.Address, account.Password);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> AsUserAsync(User user, HttpMethod method, string url, object? body = null)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        return await ReadAsync(response);
    }

    private static async Task<string> CreateTokenAsync(User user, string scope = "read", string? password = null, int days = 30)
    {
        var (status, body) = await AsUserAsync(user, HttpMethod.Post, "/api/v1/tokens", new { name = "script", scope, expiresInDays = days, password = password ?? user.Password });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("token").GetString()!;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> AsTokenAsync(User user, string token, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("Authorization", "Bearer " + token);
        using var response = await user.Http.SendAsync(request, Token);
        return await ReadAsync(response);
    }

    private static string Code(JsonElement body) => body.TryGetProperty("code", out var code) ? code.GetString()! : string.Empty;

    [Fact]
    public async Task A_Token_Is_Shown_Once_And_The_List_Never_Has_The_Secret()
    {
        var user = await SignInAsync();

        var token = await CreateTokenAsync(user);
        var (status, list) = await AsUserAsync(user, HttpMethod.Get, "/api/v1/tokens");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.StartsWith("vnt_", token, StringComparison.Ordinal);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.DoesNotContain(token[^32..], list.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("read", item.GetProperty("scope").GetString());
    }

    [Fact]
    public async Task The_Export_Of_User_Data_Lists_The_Keys_Without_Any_Secret()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
        var (_, set) = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in/secret-path-123", includeSender = false, includeSubject = false });
        var secret = set.GetProperty("secret").GetString()!;

        var (status, file) = await AsUserAsync(user, HttpMethod.Get, "/api/v1/settings/export");
        var (viaToken, _) = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/settings/export");

        Assert.Equal(HttpStatusCode.OK, status);
        var key = Assert.Single(file.GetProperty("keys").EnumerateArray());
        Assert.Equal("script", key.GetProperty("name").GetString());
        Assert.Equal("read", key.GetProperty("rights").GetString());
        Assert.Equal("hooks.example.org", key.GetProperty("webhookSite").GetString());
        var text = file.GetRawText();
        Assert.DoesNotContain(token[^32..], text, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-path-123", text, StringComparison.Ordinal);
        Assert.DoesNotContain(user.Password, text, StringComparison.Ordinal);
        Assert.NotEqual(HttpStatusCode.OK, viaToken); // a key does not read the user's data file
    }

    [Fact]
    public async Task A_Token_Is_Not_Made_Without_The_Right_Password()
    {
        var user = await SignInAsync();

        var (status, body) = await AsUserAsync(user, HttpMethod.Post, "/api/v1/tokens", new { name = "script", scope = "read", expiresInDays = 30, password = "wrong" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("wrong_password", Code(body));
    }

    [Fact]
    public async Task A_Read_Token_Reads_The_Mailbox_Without_A_Cookie_Or_A_Csrf_Token()
    {
        var user = await SignInAsync("01-plain-ascii.eml");
        var token = await CreateTokenAsync(user);

        var (folders, _) = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders");
        var (status, list) = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=10&preview=false");

        Assert.Equal(HttpStatusCode.OK, folders);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Single(list.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_Read_Token_Cannot_Send_Change_Settings_Or_Reach_Accounts_Or_Tokens()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);
        outgoing.Sent.Clear();

        var send = await AsTokenAsync(user, token, HttpMethod.Post, "/api/v1/messages", new { fromName = "A", to = new[] { new { name = "", address = "x@example.org" } }, subject = "s", text = "t" });
        var settings = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/settings");
        var tokens = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/tokens");
        var create = await AsTokenAsync(user, token, HttpMethod.Post, "/api/v1/tokens", new { name = "x", scope = "read", expiresInDays = 1, password = user.Password });
        var password = await AsTokenAsync(user, token, HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = user.Password, newPassword = "another-pass-123" });
        var delete = await AsTokenAsync(user, token, HttpMethod.Post, "/api/v1/folders", new { name = "Nope" });

        Assert.Equal(HttpStatusCode.Forbidden, send.Status);
        Assert.Equal("token_scope", Code(send.Body));
        Assert.Equal(HttpStatusCode.Forbidden, settings.Status);
        Assert.Equal(HttpStatusCode.Forbidden, tokens.Status);
        Assert.Equal(HttpStatusCode.Forbidden, create.Status);
        Assert.Equal(HttpStatusCode.Forbidden, password.Status);
        Assert.Equal(HttpStatusCode.Forbidden, delete.Status);
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task A_Send_Token_Sends_But_Still_Cannot_Change_The_Mailbox()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user, "send");
        outgoing.Sent.Clear();

        var send = await AsTokenAsync(user, token, HttpMethod.Post, "/api/v1/messages", new { fromName = "A", to = new[] { new { name = "", address = "x@example.org" } }, subject = "s", text = "t" });
        var folder = await AsTokenAsync(user, token, HttpMethod.Post, "/api/v1/folders", new { name = "Nope" });

        Assert.True(send.Status is HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.Created, send.Body.GetRawText());
        Assert.Single(outgoing.Sent);
        Assert.Equal(HttpStatusCode.Forbidden, folder.Status);
    }

    [Fact]
    public async Task A_Revoked_Token_Stops_At_Once()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);
        var (_, list) = await AsUserAsync(user, HttpMethod.Get, "/api/v1/tokens");
        var id = list.GetProperty("items")[0].GetProperty("id").GetString();

        var (revoked, _) = await AsUserAsync(user, HttpMethod.Delete, $"/api/v1/tokens/{id}");
        var (status, _) = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders");

        Assert.Equal(HttpStatusCode.NoContent, revoked);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task An_Expired_Token_Is_Refused()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);
        var store = Factory.Services.GetRequiredService<IAppTokenStore>();
        var record = Assert.Single(await store.ListAsync(user.Address, Token));
        _ = await store.UpdateAsync(user.Address, record.Id, t => t with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, Token);

        var (status, _) = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task A_Wrong_Or_Broken_Token_Is_Refused_And_Many_Guesses_Are_Slowed()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);
        var wrong = token[..^4] + (token.EndsWith("0000", StringComparison.Ordinal) ? "1111" : "0000");

        var first = await AsTokenAsync(user, wrong, HttpMethod.Get, "/api/v1/folders");
        var broken = await AsTokenAsync(user, "vnt_nonsense", HttpMethod.Get, "/api/v1/folders");
        HttpStatusCode last = default;
        for (var i = 0; i < 10; i++)
        {
            last = (await AsTokenAsync(user, wrong, HttpMethod.Get, "/api/v1/folders")).Status;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, first.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, broken.Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task With_A_Cookie_The_Cookie_Wins_And_The_Csrf_Check_Stays()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/folders") { Content = JsonContent.Create(new { name = "Sneaky" }) };
        request.Headers.Add("Cookie", SessionCookie.Name + "=" + user.Session);
        request.Headers.Add("Authorization", "Bearer " + token);
        using var response = await user.Http.SendAsync(request, Token);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_Token_Does_Not_Open_Another_Mailbox()
    {
        var alice = await SignInAsync("01-plain-ascii.eml");
        var bob = await SignInAsync();
        var token = await CreateTokenAsync(bob);

        var (status, list) = await AsTokenAsync(bob, token, HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=10&preview=false");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(list.GetProperty("items").EnumerateArray());
        Assert.NotEqual(alice.Address, bob.Address);
    }

    [Fact]
    public async Task Tokens_Are_Limited_Per_Mailbox()
    {
        var user = await SignInAsync();
        for (var i = 0; i < 3; i++)
        {
            _ = await CreateTokenAsync(user);
        }

        var (status, body) = await AsUserAsync(user, HttpMethod.Post, "/api/v1/tokens", new { name = "more", scope = "read", expiresInDays = 1, password = user.Password });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("too_many_tokens", Code(body));
    }

    [Fact]
    public async Task Tokens_Do_Not_Survive_A_Password_Changed_Elsewhere()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);
        var account = new MailAccount(user.Address, user.Password);

        await dovecot.ChangePasswordAsync(account, "changed-elsewhere-1", Token);
        using var login = await CsrfClient.PostJsonAsync(user.Http, "/api/v1/auth/login", new { address = user.Address, password = "changed-elsewhere-1", rememberMe = false }, Token);
        var (status, _) = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders");

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Changing_The_Password_Ends_The_Tokens_Unless_They_Are_Kept()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);

        var (changed, _) = await AsUserAsync(user, HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = user.Password, newPassword = "changed-here-123" });
        var after = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders");
        var left = await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token);

        Assert.True(changed is HttpStatusCode.OK or HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, after.Status);
        Assert.Empty(left);
    }

    [Fact]
    public async Task Changing_The_Password_Keeps_The_Tokens_When_Asked()
    {
        var user = await SignInAsync();
        var token = await CreateTokenAsync(user);

        var (changed, _) = await AsUserAsync(user, HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = user.Password, newPassword = "changed-here-123", keepAppTokens = true });
        var after = await AsTokenAsync(user, token, HttpMethod.Get, "/api/v1/folders");

        Assert.True(changed is HttpStatusCode.OK or HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.OK, after.Status);
    }

    [Fact]
    public async Task Creating_A_Token_Or_A_Webhook_Sends_The_Owner_A_Notice_Without_Secrets()
    {
        var user = await SignInAsync();

        var token = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
        var created = Assert.Single(outgoing.Sent);
        _ = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in/secret-path-123", includeSender = false, includeSubject = false });

        Assert.Equal(2, outgoing.Sent.Count);
        foreach (var message in outgoing.Sent)
        {
            Assert.Equal(user.Address, Assert.Single(message.To).Address);
            Assert.DoesNotContain(token[^32..], message.Text ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-path-123", message.Text ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_Webhook_Announces_New_Mail_With_A_Signature_And_Without_Text()
    {
        var user = await SignInAsync("01-plain-ascii.eml");
        _ = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
        var (put, set) = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in", includeSender = false, includeSubject = false });
        var secret = set.GetProperty("secret").GetString()!;
        var runner = Factory.Services.GetRequiredService<WebhookRunner>();
        var account = new MailAccount(user.Address, user.Password);

        await runner.RunOnceAsync(Token);
        Assert.Empty(sender.Calls);
        await dovecot.SaveFixtureAsync(account, "INBOX", "03-koi8r-8bit.eml", Token);
        await runner.RunOnceAsync(Token);
        await runner.RunOnceAsync(Token);

        Assert.Equal(HttpStatusCode.OK, put);
        var call = Assert.Single(sender.Calls);
        Assert.Equal("https://hooks.example.org/in", call.Address.ToString());
        using var payload = JsonDocument.Parse(call.Body);
        Assert.Equal("message.new", payload.RootElement.GetProperty("event").GetString());
        Assert.False(payload.RootElement.TryGetProperty("subject", out _));
        Assert.False(payload.RootElement.TryGetProperty("from", out _));
        var signature = call.Headers[WebhookPayload.SignatureHeader];
        var timestamp = signature.Split(',')[0][2..];
        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + call.Body)));
        Assert.Equal("v1=" + expected, signature.Split(',')[1]);
    }

    [Fact]
    public async Task A_Webhook_That_Does_Not_Answer_Does_Not_Hold_Back_The_Others()
    {
        // Four webhooks whose servers never answer: a round that goes one after another would be stuck in the first for minutes (attempts x time limit x messages)
        // and the other three would not even be called. All four must be in flight at the same time.
        var users = new List<User>();
        for (var i = 0; i < 4; i++)
        {
            var user = await SignInAsync("01-plain-ascii.eml");
            _ = await CreateTokenAsync(user);
            var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
            _ = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = $"https://hung{i}.example.org/in", includeSender = false, includeSubject = false });
            users.Add(user);
        }

        var runner = Factory.Services.GetRequiredService<WebhookRunner>();
        await runner.RunOnceAsync(Token); // the first look is the starting point
        foreach (var user in users)
        {
            await dovecot.SaveFixtureAsync(new MailAccount(user.Address, user.Password), "INBOX", "03-koi8r-8bit.eml", Token);
        }

        sender.Before = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var round = runner.RunOnceAsync(stop.Token);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (sender.Calls.Select(c => c.Address.Host).Distinct().Count() < 4 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100, Token);
        }

        Assert.Equal(4, sender.Calls.Select(c => c.Address.Host).Distinct().Count());
        Assert.False(round.IsCompleted, "the hung calls are still waiting: the round is not over");
        await stop.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => round);
    }

    [Fact]
    public async Task Two_Instances_Announce_A_Message_Once()
    {
        var user = await SignInAsync("01-plain-ascii.eml");
        _ = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
        _ = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in", includeSender = false, includeSubject = false });
        var first = Factory.Services.GetRequiredService<WebhookRunner>();
        var second = ActivatorUtilities.CreateInstance<WebhookRunner>(Factory.Services); // another instance, the same shared state
        var account = new MailAccount(user.Address, user.Password);
        await first.RunOnceAsync(Token);

        await dovecot.SaveFixtureAsync(account, "INBOX", "03-koi8r-8bit.eml", Token);
        await Task.WhenAll(first.RunOnceAsync(Token), second.RunOnceAsync(Token));
        await Task.WhenAll(first.RunOnceAsync(Token), second.RunOnceAsync(Token));

        _ = Assert.Single(sender.Calls);
    }

    [Fact]
    public async Task Mail_That_Arrived_While_The_Server_Was_Down_Is_Announced_After_A_Restart()
    {
        var user = await SignInAsync("01-plain-ascii.eml");
        _ = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
        _ = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in", includeSender = false, includeSubject = false });
        var before = Factory.Services.GetRequiredService<WebhookRunner>();
        var account = new MailAccount(user.Address, user.Password);
        await before.RunOnceAsync(Token);

        await dovecot.SaveFixtureAsync(account, "INBOX", "03-koi8r-8bit.eml", Token); // "the server is down": no round runs
        var after = ActivatorUtilities.CreateInstance<WebhookRunner>(Factory.Services); // a new process with nothing in memory
        await after.RunOnceAsync(Token);

        _ = Assert.Single(sender.Calls);
    }

    [Fact]
    public async Task More_Than_A_Page_Of_Mail_Between_Two_Rounds_Is_Announced_Once_Each_Against_A_Real_Server()
    {
        var user = await SignInAsync("01-plain-ascii.eml");
        _ = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;
        _ = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in", includeSender = false, includeSubject = false });
        var runner = Factory.Services.GetRequiredService<WebhookRunner>();
        await runner.RunOnceAsync(Token); // the first look

        await dovecot.FillInboxAsync(new MailAccount(user.Address, user.Password), 250, Token); // 2.5 pages of the inbox arrive between two rounds
        for (var round = 0; round < 8 && sender.Calls.Count < 250; round++)
        {
            await runner.RunOnceAsync(Token);
        }

        Assert.Equal(250, sender.Calls.Count);
        Assert.Equal(250, sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct().Count());
        var uids = sender.Calls.Select(c => MessageId.Parse(JsonElement.Parse(c.Body).GetProperty("messageId").GetString()!, null).Uid).ToList();
        Assert.Equal(uids.Order(), uids); // in the order they arrived
        Assert.Equal(250, uids.Distinct().Count());
        await runner.RunOnceAsync(Token);
        Assert.Equal(250, sender.Calls.Count); // and not again
    }

    [Fact]
    public async Task A_Webhook_That_Keeps_Failing_Is_Switched_Off()
    {
        var user = await SignInAsync("01-plain-ascii.eml");
        _ = await CreateTokenAsync(user);
        var store = Factory.Services.GetRequiredService<IAppTokenStore>();
        var id = (await store.ListAsync(user.Address, Token)).Single().Id;
        _ = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url = "https://hooks.example.org/in", includeSender = true, includeSubject = true });
        var runner = Factory.Services.GetRequiredService<WebhookRunner>();
        var account = new MailAccount(user.Address, user.Password);
        sender.Succeed = false;

        await runner.RunOnceAsync(Token);
        await dovecot.SaveFixtureAsync(account, "INBOX", "03-koi8r-8bit.eml", Token);
        await dovecot.SaveFixtureAsync(account, "INBOX", "05-utf8-base64.eml", Token);
        await runner.RunOnceAsync(Token);
        var calls = sender.Calls.Count;
        await runner.RunOnceAsync(Token);

        var record = (await store.ListAsync(user.Address, Token)).Single();
        Assert.NotNull(record.Webhook!.DisabledAt);
        Assert.Equal(calls, sender.Calls.Count);
    }

    [Fact]
    public async Task A_Webhook_Address_That_Is_Not_Public_Https_Is_Refused()
    {
        var user = await SignInAsync();
        _ = await CreateTokenAsync(user);
        var id = (await Factory.Services.GetRequiredService<IAppTokenStore>().ListAsync(user.Address, Token)).Single().Id;

        foreach (var url in new[] { "http://hooks.example.org/in", "https://localhost/in", "https://127.0.0.1/in", "https://10.0.0.5/in", "https://user:pw@hooks.example.org/in", "https://hooks.example.org:8443/in", "https://intranet/in" })
        {
            var (status, body) = await AsUserAsync(user, HttpMethod.Put, $"/api/v1/tokens/{id}/webhook", new { url, includeSender = false, includeSubject = false });

            Assert.True(status == HttpStatusCode.BadRequest, url);
            Assert.Equal("webhook_address_refused", Code(body));
        }
    }
}
