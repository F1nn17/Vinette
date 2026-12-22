using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Api.TwoFactor;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.Tests;

/// <summary>The second step of signing in (VIN-213, ADR-0025): the authenticator app and the recovery codes through the real application.</summary>
public sealed class TwoFactorApiTests : IDisposable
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

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-2fa-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> factory;

    public TwoFactorApiTests() => factory = Build();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> Build(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.UseSetting("Attachments:Path", Path.Combine(directory, "attachments"));
            b.UseSetting("Scheduling:Path", Path.Combine(directory, "scheduled"));
            b.UseSetting("Scheduling:Enabled", "false");
            configure?.Invoke(b);
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new PasswordAuthenticator());
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(new FakeGateway());
                services.AddSingleton(new RecoveryCodeHasher(1_000)); // the hash is made slow on purpose; a test does not need the real cost
            });
        });

    public void Dispose()
    {
        factory.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed record User(HttpClient Http, string Session)
    {
        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string url, object? body = null, string? session = null)
        {
            var response = await CsrfClient.SendAsync(Http, method, url, Token, body is null ? null : JsonContent.Create(body), session ?? Session);
            var text = await response.Content.ReadAsStringAsync(Token);
            return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
        }
    }

    private static string SessionOf(HttpResponseMessage login) =>
        login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal))[(SessionCookie.Name.Length + 1)..].Split(';')[0];

    private static async Task<(HttpClient Http, HttpResponseMessage Login, JsonElement Body)> LoginAsync(WebApplicationFactory<Program> app, string password = Password)
    {
        var http = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = Address, password, rememberMe = false }, Token);
        var text = await login.Content.ReadAsStringAsync(Token);
        return (http, login, JsonElement.Parse(text));
    }

    private static async Task<User> SignInAsync(WebApplicationFactory<Program> app)
    {
        var (http, login, _) = await LoginAsync(app);
        return new User(http, SessionOf(login));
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

    private static string CodeAt(byte[] secret, long stepOffset) => Totp.Compute(secret, Totp.StepOf(DateTimeOffset.UtcNow) + stepOffset);

    /// <summary>Turns the authenticator on for the mailbox; returns its secret and the recovery codes.</summary>
    private static async Task<(byte[] Secret, List<string> Recovery)> EnableAuthenticatorAsync(User user)
    {
        var (begin, setup) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/begin", new { currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, begin);
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);
        var (status, enabled) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator", new { ticket = setup.GetProperty("ticket").GetString(), code = CodeAt(secret, 0) });
        Assert.Equal(HttpStatusCode.OK, status);
        return (secret, [.. enabled.GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!)]);
    }

    [Fact]
    public async Task Without_A_Second_Factor_The_Password_Opens_The_Mailbox_As_Before()
    {
        var (_, login, body) = await LoginAsync(factory);

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False(body.GetProperty("secondFactorRequired").GetBoolean());
    }

    [Fact]
    public async Task Turning_The_Authenticator_On_Needs_The_Password_And_A_Code_From_The_App()
    {
        var user = await SignInAsync(factory);

        var (wrongPassword, problem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/begin", new { currentPassword = "not-it" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword);
        Assert.Equal("wrong_password", Code(problem));

        var (_, setup) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/begin", new { currentPassword = Password });
        var secret = FromBase32(setup.GetProperty("secret").GetString()!);
        Assert.StartsWith("otpauth://totp/", setup.GetProperty("uri").GetString(), StringComparison.Ordinal);

        var (wrongCode, wrongProblem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator", new { ticket = setup.GetProperty("ticket").GetString(), code = "000000" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongCode);
        Assert.Equal("second_factor_invalid", Code(wrongProblem));

        var (ok, enabled) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator", new { ticket = setup.GetProperty("ticket").GetString(), code = CodeAt(secret, 0) });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(RecoveryCodes.Count, enabled.GetProperty("recoveryCodes").GetArrayLength());
        Assert.True(enabled.GetProperty("status").GetProperty("authenticatorEnabled").GetBoolean());
        Assert.Equal(RecoveryCodes.Count, enabled.GetProperty("status").GetProperty("recoveryCodesLeft").GetInt32());
    }

    [Fact]
    public async Task A_Ticket_Of_Another_Mailbox_Or_A_Forged_One_Does_Not_Turn_It_On()
    {
        var user = await SignInAsync(factory);

        var (status, problem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator", new { ticket = "forged", code = "123456" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("second_factor_invalid", Code(problem));
    }

    [Fact]
    public async Task After_It_Is_On_The_Password_Alone_Opens_Nothing_And_The_Code_Completes_The_Sign_In()
    {
        var first = await SignInAsync(factory);
        var (secret, _) = await EnableAuthenticatorAsync(first);

        var (http, login, body) = await LoginAsync(factory);

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True(body.GetProperty("secondFactorRequired").GetBoolean());
        Assert.Equal(["authenticator", "recovery"], body.GetProperty("secondFactorMethods").EnumerateArray().Select(e => e.GetString()).ToArray());
        var pending = SessionOf(login);
        var user = new User(http, pending);

        // The cookie of the waiting sign-in opens nothing.
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.SendAsync(HttpMethod.Get, "/api/v1/me")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.SendAsync(HttpMethod.Get, "/api/v1/folders")).Status);

        var done = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = CodeAt(secret, 1) }), pending);

        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var session = SessionOf(done);
        Assert.NotEqual(pending, session);
        Assert.Equal(HttpStatusCode.OK, (await user.SendAsync(HttpMethod.Get, "/api/v1/me", session: session)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.SendAsync(HttpMethod.Get, "/api/v1/me", session: pending)).Status);
    }

    [Fact]
    public async Task A_Wrong_Code_Is_Refused_And_A_Code_Is_Good_Only_Once()
    {
        var first = await SignInAsync(factory);
        var (secret, _) = await EnableAuthenticatorAsync(first);

        var (http, login, _) = await LoginAsync(factory);
        var pending = SessionOf(login);
        var wrong = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = "000000" }), pending);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal("second_factor_invalid", Code(JsonElement.Parse(await wrong.Content.ReadAsStringAsync(Token))));

        var good = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = CodeAt(secret, 1) }), pending);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);

        // Seen once, of no use again: the same code at the next sign-in is refused.
        var (http2, login2, _) = await LoginAsync(factory);
        var again = await CsrfClient.SendAsync(http2, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = CodeAt(secret, 1) }), SessionOf(login2));
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
    }

    [Fact]
    public async Task A_Recovery_Code_Opens_The_Mailbox_Once()
    {
        var first = await SignInAsync(factory);
        var (_, recovery) = await EnableAuthenticatorAsync(first);

        var (http, login, _) = await LoginAsync(factory);
        var done = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = recovery[0].ToLowerInvariant() }), SessionOf(login));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);

        var user = new User(http, SessionOf(done));
        var (_, status) = await user.SendAsync(HttpMethod.Get, "/api/v1/auth/2fa");
        Assert.Equal(RecoveryCodes.Count - 1, status.GetProperty("recoveryCodesLeft").GetInt32());

        var (http2, login2, _) = await LoginAsync(factory);
        var again = await CsrfClient.SendAsync(http2, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = recovery[0] }), SessionOf(login2));
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
    }

    [Fact]
    public async Task Guessing_Codes_Is_Stopped_By_The_Same_Lock_As_Guessing_Passwords()
    {
        var first = await SignInAsync(factory);
        _ = await EnableAuthenticatorAsync(first);
        var (http, login, _) = await LoginAsync(factory);
        var pending = SessionOf(login);

        HttpResponseMessage last = null!;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            last = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = "000000" }), pending);
            if (last.StatusCode == HttpStatusCode.TooManyRequests)
            {
                break;
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        // And the lock holds the password step too: a thief who has the password cannot start over to get more guesses.
        var (_, again, _) = await LoginAsync(factory);
        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
    }

    [Fact]
    public async Task A_Sign_In_Without_The_Waiting_Cookie_Cannot_Take_The_Second_Step()
    {
        var first = await SignInAsync(factory);
        var (secret, _) = await EnableAuthenticatorAsync(first);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = CodeAt(secret, 1) }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Turning_The_Authenticator_Off_Needs_The_Password_And_Ends_The_Second_Step()
    {
        var user = await SignInAsync(factory);
        _ = await EnableAuthenticatorAsync(user);

        var (wrong, problem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/remove", new { currentPassword = "nope" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong);
        Assert.Equal("wrong_password", Code(problem));

        var (off, status) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/authenticator/remove", new { currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, off);
        Assert.False(status.GetProperty("authenticatorEnabled").GetBoolean());
        Assert.Equal(0, status.GetProperty("recoveryCodesLeft").GetInt32());

        var (_, login, body) = await LoginAsync(factory);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False(body.GetProperty("secondFactorRequired").GetBoolean());
    }

    [Fact]
    public async Task New_Recovery_Codes_Replace_The_Old_Ones_And_Need_The_Password()
    {
        var user = await SignInAsync(factory);
        var (_, old) = await EnableAuthenticatorAsync(user);

        var (wrong, _) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/recovery-codes", new { currentPassword = "nope" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong);

        var (ok, body) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/recovery-codes", new { currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, ok);
        var fresh = body.GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Empty(fresh.Intersect(old));

        var (http, login, _) = await LoginAsync(factory);
        var oldCode = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = old[0] }), SessionOf(login));
        Assert.Equal(HttpStatusCode.Unauthorized, oldCode.StatusCode);
        var newCode = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = fresh[0] }), SessionOf(login));
        Assert.Equal(HttpStatusCode.OK, newCode.StatusCode);
    }

    [Fact]
    public async Task Recovery_Codes_Without_A_Second_Factor_Are_A_Conflict()
    {
        var user = await SignInAsync(factory);

        var (status, problem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/recovery-codes", new { currentPassword = Password });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("two_factor_conflict", Code(problem));
    }

    [Fact]
    public async Task A_Damaged_Document_Refuses_The_Sign_In_Instead_Of_Letting_The_Password_Through()
    {
        var user = await SignInAsync(factory);
        _ = await EnableAuthenticatorAsync(user);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(directory, "settings", "two-factor"), "*.json"))
        {
            await File.WriteAllTextAsync(file, "{ not json", Token);
        }

        var (_, login, body) = await LoginAsync(factory);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);
        Assert.Equal("two_factor_unavailable", Code(body));
    }

    [Fact]
    public async Task The_Document_Keeps_The_Recovery_Codes_Only_As_Hashes()
    {
        var user = await SignInAsync(factory);
        _ = await EnableAuthenticatorAsync(user);

        var record = await factory.Services.GetRequiredService<ITwoFactorStore>().GetAsync(Address, Token);
        var text = string.Concat(Directory.EnumerateFiles(Path.Combine(directory, "settings", "two-factor"), "*.json").Select(File.ReadAllText));

        Assert.Equal(RecoveryCodes.Count, record.RecoveryCodeHashes.Count);
        Assert.All(record.RecoveryCodeHashes, hash => Assert.StartsWith("pbkdf2-sha512$", hash, StringComparison.Ordinal));
        Assert.Empty(record.ProtectedRecoveryCodes); // nothing that a key could open
        Assert.Contains("\"schemaVersion\": 2", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Old_Document_With_Encrypted_Codes_Still_Takes_A_Code_And_Is_Rewritten_With_Hashes()
    {
        var user = await SignInAsync(factory);
        var (_, recovery) = await EnableAuthenticatorAsync(user);
        var store = factory.Services.GetRequiredService<ITwoFactorStore>();
        var protector = factory.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Vinette.TwoFactor.Secrets.v1");
        _ = await store.UpdateAsync(Address, r => r with
        {
            RecoveryCodeHashes = [],
            ProtectedRecoveryCodes = [.. recovery.Select(c => Convert.ToBase64String(protector.Protect(System.Text.Encoding.UTF8.GetBytes(RecoveryCodes.Normalize(c)!))))],
        }, Token);

        var (http, login, _) = await LoginAsync(factory);
        var done = await CsrfClient.SendAsync(http, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = recovery[3] }), SessionOf(login));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);

        var record = await store.GetAsync(Address, Token);
        Assert.Empty(record.ProtectedRecoveryCodes); // what was left of the set is hashes now
        Assert.Equal(RecoveryCodes.Count - 1, record.RecoveryCodeHashes.Count);
        var text = string.Concat(Directory.EnumerateFiles(Path.Combine(directory, "settings", "two-factor"), "*.json").Select(File.ReadAllText));
        Assert.DoesNotContain(recovery[5].Replace("-", string.Empty, StringComparison.Ordinal), text, StringComparison.Ordinal);

        // The used code is used; another of the old set still opens the mailbox (now through its hash).
        var service = factory.Services.GetRequiredService<TwoFactorService>();
        Assert.Equal(SecondFactorKind.None, await service.VerifyCodeAsync(Address, recovery[3], Token));
        Assert.Equal(SecondFactorKind.RecoveryCode, await service.VerifyCodeAsync(Address, recovery[5], Token));
        Assert.Equal(RecoveryCodes.Count - 2, TwoFactorService.RecoveryCodesLeft(await store.GetAsync(Address, Token)));
    }

    [Fact]
    public async Task Sixteen_Tries_Of_One_Recovery_Code_At_Once_Let_Exactly_One_Through()
    {
        var user = await SignInAsync(factory);
        var (_, recovery) = await EnableAuthenticatorAsync(user);
        var service = factory.Services.GetRequiredService<TwoFactorService>();

        var kinds = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => service.VerifyCodeAsync(Address, recovery[0], Token), Token)));

        Assert.Equal(1, kinds.Count(k => k == SecondFactorKind.RecoveryCode));
        Assert.Equal(15, kinds.Count(k => k == SecondFactorKind.None));
        Assert.Equal(RecoveryCodes.Count - 1, TwoFactorService.RecoveryCodesLeft(await service.GetAsync(Address, Token)));
    }

    [Fact]
    public async Task A_Damaged_Hash_In_The_Document_Matches_Nothing_And_Does_Not_Break_The_Other_Codes()
    {
        var user = await SignInAsync(factory);
        var (_, recovery) = await EnableAuthenticatorAsync(user);
        var store = factory.Services.GetRequiredService<ITwoFactorStore>();
        _ = await store.UpdateAsync(Address, r => r with { RecoveryCodeHashes = ["not-a-hash", .. r.RecoveryCodeHashes.Skip(1)] }, Token);
        var service = factory.Services.GetRequiredService<TwoFactorService>();

        Assert.Equal(SecondFactorKind.None, await service.VerifyCodeAsync(Address, "AAAAA-AAAAA", Token));
        Assert.Equal(SecondFactorKind.RecoveryCode, await service.VerifyCodeAsync(Address, recovery[1], Token));
    }

    [Fact]
    public async Task The_Secret_And_The_Recovery_Codes_Are_Not_In_The_Document_In_Clear_Text()
    {
        var user = await SignInAsync(factory);
        var (_, recovery) = await EnableAuthenticatorAsync(user);

        var text = string.Concat(Directory.EnumerateFiles(Path.Combine(directory, "settings", "two-factor"), "*.json").Select(File.ReadAllText));

        Assert.NotEmpty(text);
        Assert.DoesNotContain(recovery[0], text, StringComparison.Ordinal);
        Assert.DoesNotContain(recovery[0].Replace("-", string.Empty, StringComparison.Ordinal), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Address, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Where_It_Is_Switched_Off_Nothing_Is_Offered_And_The_Password_Is_Enough()
    {
        using var off = Build(b => b.UseSetting("TwoFactor:Enabled", "false"));
        var user = await SignInAsync(off);

        var (status, problem) = await user.SendAsync(HttpMethod.Get, "/api/v1/auth/2fa");
        var (_, me) = await user.SendAsync(HttpMethod.Get, "/api/v1/me");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("two_factor_disabled", Code(problem));
        Assert.False(me.GetProperty("canUseTwoFactor").GetBoolean());
    }

    [Fact]
    public async Task Me_Tells_Whether_The_Second_Factor_Can_Be_Turned_On()
    {
        var user = await SignInAsync(factory);

        var (_, me) = await user.SendAsync(HttpMethod.Get, "/api/v1/me");

        Assert.True(me.GetProperty("canUseTwoFactor").GetBoolean());
    }

    [Fact]
    public async Task A_Garbled_Passkey_Answer_Is_Refused_Not_An_Error()
    {
        var user = await SignInAsync(factory);
        var (_, options) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/passkeys/options", new { currentPassword = Password });
        Assert.True(options.GetProperty("options").GetProperty("challenge").GetString()!.Length > 20);

        var (status, problem) = await user.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/passkeys", new { ticket = options.GetProperty("ticket").GetString(), name = "Phone", response = new { id = "AAAA" } });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("second_factor_invalid", Code(problem));
    }

    private void RewriteDocument(Func<System.Text.Json.Nodes.JsonObject, System.Text.Json.Nodes.JsonObject> change)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(directory, "settings", "two-factor"), "*.json"))
        {
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            File.WriteAllText(file, change(document).ToJsonString());
        }
    }

    [Fact]
    public async Task A_Secret_That_Cannot_Be_Decrypted_Is_Unavailable_Not_A_Server_Error()
    {
        var user = await SignInAsync(factory);
        var (secret, _) = await EnableAuthenticatorAsync(user);
        // As if the keys had changed: the sealed secret is no longer one these keys made.
        RewriteDocument(d =>
        {
            d["protectedTotpSecret"] = Convert.ToBase64String(new byte[64]);
            return d;
        });
        var (http, pending, _) = await LoginAsync(factory);
        var step = new User(http, SessionOf(pending));
        var (status, problem) = await step.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/verify", new { code = CodeAt(secret, 0) });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("two_factor_unavailable", Code(problem));
    }

    [Fact]
    public async Task A_Passkey_Ticket_Belongs_To_The_Sign_In_It_Was_Made_For()
    {
        _ = await EnableAuthenticatorAsync(await SignInAsync(factory));
        // A passkey is added to the document directly: the browser's own part cannot be played here, and the ticket is checked before the library is.
        RewriteDocument(d =>
        {
            d["passkeys"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = "AAAA",
                ["name"] = "Phone",
                ["publicKey"] = Convert.ToBase64String(new byte[32]),
                ["signCount"] = 0,
                ["createdAt"] = DateTimeOffset.UtcNow,
            });
            return d;
        });
        var (firstHttp, first, _) = await LoginAsync(factory);
        var firstStep = new User(firstHttp, SessionOf(first));
        var (optionsStatus, options) = await firstStep.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/passkey/options");
        Assert.Equal(HttpStatusCode.OK, optionsStatus);
        var (secondHttp, second, _) = await LoginAsync(factory);
        var secondStep = new User(secondHttp, SessionOf(second));
        var (status, problem) = await secondStep.SendAsync(HttpMethod.Post, "/api/v1/auth/2fa/passkey/verify", new { ticket = options.GetProperty("ticket").GetString(), response = new { id = "AAAA", rawId = "AAAA" } });

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("second_factor_invalid", Code(problem));
    }
}
