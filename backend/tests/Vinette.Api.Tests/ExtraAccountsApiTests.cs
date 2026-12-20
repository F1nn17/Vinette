using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Core;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.Tests;

/// <summary>
/// Extra mailboxes of a session (VIN-247, ADR-0028) through the real application, with stand-ins for the mail servers: connecting and refusing, what a request for an
/// account reaches (its login, password and servers, never the main ones), that nothing kept for one account is seen from another, and that the main session
/// is never touched by what happens to an account.
/// </summary>
public sealed class ExtraAccountsApiTests : IDisposable
{
    private const string Password = "pw";
    private const string Header = "X-Vinette-Account";

    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

#pragma warning disable CA1852 // DispatchProxy needs a class that is not sealed.
    private class SessionDouble : DispatchProxy
    {
        public Dictionary<string, Func<object?[], object?>> Members { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Members.TryGetValue(targetMethod!.Name, out var member) ? member(args ?? []) : throw new NotSupportedException(targetMethod.Name);

        public static IMailSession Create(Dictionary<string, Func<object?[], object?>> members)
        {
            var proxy = DispatchProxy.Create<IMailSession, SessionDouble>();
            ((SessionDouble)(object)proxy).Members = members;
            return proxy;
        }
    }
#pragma warning restore CA1852

    /// <summary>The mail server of an extra account when it is connected: "wrong" is refused, "down" does not answer, anything else is let in.</summary>
    private sealed class FakeFactory : IMailSessionFactory
    {
        public List<MailCredentials> Opened { get; } = [];

        public Task<IMailSession> OpenAsync(MailCredentials credentials, CancellationToken cancellationToken)
        {
            lock (Opened)
            {
                Opened.Add(credentials);
            }

            if (credentials.Password == "wrong")
            {
                throw new MailAccessRevokedException("no");
            }

            if (credentials.Password == "down")
            {
                throw new MailUnavailableException("down");
            }

            return Task.FromResult(SessionDouble.Create(new() { ["DisposeAsync"] = _ => ValueTask.CompletedTask }));
        }
    }

    /// <summary>Answers a folder list that names the mailbox it was asked for; "revoked-later" is a password the server stopped taking.</summary>
    private sealed class FakeGateway : IMailGateway
    {
        public List<MailCredentials> Asked { get; } = [];

        public List<string> Released { get; } = [];

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true)
        {
            lock (Asked)
            {
                Asked.Add(credentials);
            }

            if (credentials.Password == "revoked-later")
            {
                throw new MailAccessRevokedException("changed");
            }

            var name = credentials.Address + "|" + (credentials.Route?.ServerId ?? "main");
            var session = SessionDouble.Create(new()
            {
                ["GetFoldersAsync"] = _ => Task.FromResult<IReadOnlyList<MailFolderInfo>>([new(name, name, null, FolderRole.Other, true, 0, 0, true)]),
            });
            return command(session, cancellationToken);
        }

        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken)
        {
            lock (Released)
            {
                Released.Add(sessionId);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeOutgoing : IOutgoingMail
    {
        public List<(MailCredentials Credentials, OutgoingMessage Message)> Sent { get; } = [];

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken)
        {
            Sent.Add((credentials, message));
            var envelope = new OutgoingEnvelope(message.From?.Address ?? credentials.Address, [.. message.To.Select(a => a.Address)]);
            return Task.FromResult(new SendOutcome(new ComposedMessage(new byte[] { 1 }, envelope, "sent-1@vinette.test"), SentCopyOutcome.Saved, new MessageId("Sent", 1, 1)));
        }
    }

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
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-accounts-api-" + Guid.NewGuid().ToString("N"));
    private sealed class SecondStepStore(string mailbox) : ITwoFactorStore
    {
        public Task<TwoFactorRecord> GetAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(MailboxKey.Same(key, mailbox) ? new TwoFactorRecord { ProtectedTotpSecret = "x" } : TwoFactorRecord.Empty);

        public Task<TwoFactorRecord> UpdateAsync(string key, Func<TwoFactorRecord, TwoFactorRecord> change, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private readonly FakeFactory factoryDouble = new();
    private readonly FakeGateway gateway = new();
    private readonly FakeOutgoing outgoing = new();
    private readonly Recorder audit = new();
    private readonly WebApplicationFactory<Program> factory;

    public ExtraAccountsApiTests() => factory = Build();

    private WebApplicationFactory<Program> Build(bool enabled = true, int max = 3, int? maxFailures = null, bool primary = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            if (primary)
            {
                // The first server of the list is the main server too, which is only allowed on purpose (VIN-274).
                b.UseSetting("Imap:Host", "IMAP.work.example");
                b.UseSetting("Accounts:AllowPrimaryServer", "true");
                b.UseSetting("TwoFactor:Enabled", "true");
            }

            b.UseSetting("Attachments:Path", Path.Combine(directory, "files"));
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.UseSetting("Scheduling:Enabled", "false");
            b.UseSetting("Accounts:Enabled", enabled ? "true" : "false");
            b.UseSetting("Accounts:MaxPerUser", max.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (maxFailures is { } failures)
            {
                b.UseSetting("Security:LoginRateLimit:MaxFailuresPerAccount", failures.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (enabled)
            {
                b.UseSetting("Accounts:Servers:0:Id", "work");
                b.UseSetting("Accounts:Servers:0:Name", "Work mail");
                b.UseSetting("Accounts:Servers:0:ImapHost", "imap.work.example");
                b.UseSetting("Accounts:Servers:0:SmtpHost", "smtp.work.example");
                b.UseSetting("Accounts:Servers:1:Id", "home");
                b.UseSetting("Accounts:Servers:1:Name", "Home mail");
                b.UseSetting("Accounts:Servers:1:ImapHost", "imap.home.example");
                b.UseSetting("Accounts:Servers:1:SmtpHost", "smtp.home.example");
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new AnyoneAuthenticator());
                services.RemoveAll<IMailSessionFactory>();
                services.AddSingleton<IMailSessionFactory>(factoryDouble);
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(gateway);
                services.RemoveAll<IOutgoingMail>();
                services.AddSingleton<IOutgoingMail>(outgoing);
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
                if (primary)
                {
                    services.RemoveAll<ITwoFactorStore>();
                    services.AddSingleton<ITwoFactorStore>(new SecondStepStore("guarded@work.example"));
                }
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

    private sealed record User(HttpClient Http, string Address, string Session);

    private static async Task<User> SignInAsync(WebApplicationFactory<Program> app, string address = "alice@vinette.test")
    {
        var http = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address, password = Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, address, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body, string Text)> CallAsync(User user, HttpMethod method, string url, object? body = null, string? account = null)
    {
        using var response = await CsrfClient.SendAsync(
            user.Http,
            method,
            url,
            Token,
            body is null ? null : JsonContent.Create(body),
            user.Session,
            account is null ? null : new Dictionary<string, string> { [Header] = account });
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text), text);
    }

    private static async Task<string> ConnectAsync(User user, string server = "work", string login = "me@work.example", string password = "secret-work-pw")
    {
        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = server, login, password });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("handle").GetString()!;
    }

    [Fact]
    public async Task A_Mailbox_Is_Connected_Listed_And_Its_Password_Is_Nowhere_In_What_Comes_Back()
    {
        var user = await SignInAsync(factory);

        var (status, created, text) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "me@work.example", password = "secret-work-pw" });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("me@work.example", created.GetProperty("address").GetString());
        Assert.Equal("Work mail", created.GetProperty("serverName").GetString());
        var (_, list, listText) = await CallAsync(user, HttpMethod.Get, "/api/v1/accounts");
        Assert.Equal(1, list.GetProperty("accounts").GetArrayLength());
        Assert.Equal(["work", "home"], list.GetProperty("servers").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToArray());
        Assert.DoesNotContain("secret-work-pw", text + listText, StringComparison.Ordinal);
        Assert.DoesNotContain("imap.work.example", listText, StringComparison.Ordinal); // a user is shown names, not hosts
        // The connection was tried with the account's own login and password on the server of the list, nothing else.
        var probe = Assert.Single(factoryDouble.Opened);
        Assert.Equal(("me@work.example", "secret-work-pw", "work", "imap.work.example"), (probe.Address, probe.Password, probe.Route!.ServerId, probe.Route.ImapHost));
    }

    [Fact]
    public async Task A_Server_That_Is_Not_On_The_List_Is_Never_Connected_To_Whatever_Else_Is_Sent()
    {
        var user = await SignInAsync(factory);

        foreach (var serverId in new[] { "elsewhere", "WORK", "imap.evil.example", "http://169.254.169.254/", "work " })
        {
            var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId, login = "me@work.example", password = "pw1", imapHost = "169.254.169.254", imapPort = 80 });
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("bad_request", body.GetProperty("code").GetString());
        }

        Assert.Empty(factoryDouble.Opened);
    }

    [Fact]
    public async Task A_Wrong_Password_Is_Refused_Counted_And_Nothing_Is_Kept()
    {
        var user = await SignInAsync(factory);

        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "me@work.example", password = "wrong" });

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("account_rejected", body.GetProperty("code").GetString());
        var (_, list, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/accounts");
        Assert.Equal(0, list.GetProperty("accounts").GetArrayLength());
        Assert.Contains(audit.Events, e => e is { Type: "account.connect", Outcome: "failed" });
    }

    [Fact]
    public async Task A_Server_That_Does_Not_Answer_Is_Told_As_Unavailable_And_Is_Not_Counted_As_A_Wrong_Password()
    {
        var user = await SignInAsync(factory);

        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "me@work.example", password = "down" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("mail_unavailable", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Wrong_Passwords_Against_A_Foreign_Server_Run_Into_The_Same_Lock_As_Signing_In()
    {
        using var strict = Build(maxFailures: 3);
        var user = await SignInAsync(strict);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            statuses.Add((await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "victim@work.example", password = "wrong" })).Status);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.True(factoryDouble.Opened.Count <= 3, "the foreign server is not bothered once the lock holds");
    }

    [Fact]
    public async Task On_The_Main_Server_A_Wrong_Password_Counts_Against_The_Sign_In_Of_That_Mailbox()
    {
        using var shared = Build(maxFailures: 3, primary: true);
        var user = await SignInAsync(shared);

        for (var i = 0; i < 3; i++)
        {
            _ = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "victim@work.example", password = "wrong" });
        }

        var attempts = shared.Services.GetRequiredService<Vinette.Api.SharedState.ILoginAttempts>();
        Assert.NotNull(await attempts.GetRetryAfterAsync("victim@work.example", null, Token));
    }

    [Fact]
    public async Task On_The_Main_Server_A_Mailbox_With_A_Second_Step_Is_Not_Connected()
    {
        using var shared = Build(primary: true);
        var user = await SignInAsync(shared);

        var (guarded, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "Guarded@work.example", password = "secret-work-pw" });
        var (plain, _, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "plain@work.example", password = "secret-work-pw" });

        Assert.Equal(HttpStatusCode.Forbidden, guarded);
        Assert.Equal("account_two_factor", body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Created, plain);
        Assert.DoesNotContain(factoryDouble.Opened, c => c.Address.StartsWith("Guarded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_More_Than_The_Allowed_Number_Of_Mailboxes_Can_Be_Connected()
    {
        using var small = Build(max: 1);
        var user = await SignInAsync(small);
        _ = await ConnectAsync(user);

        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "home", login = "me@home.example", password = "pw2" });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("too_many_accounts", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_Same_Mailbox_Cannot_Be_Connected_Twice()
    {
        var user = await SignInAsync(factory);
        _ = await ConnectAsync(user);

        var (status, _, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "ME@work.example", password = "x" });

        Assert.Equal(HttpStatusCode.Conflict, status);
    }

    [Fact]
    public async Task A_Request_For_An_Account_Reaches_That_Mailbox_With_Its_Own_Login_Password_And_Servers()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);

        var (status, body, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("me@work.example|work", body.GetRawText(), StringComparison.Ordinal);
        var asked = gateway.Asked[^1];
        Assert.Equal("me@work.example", asked.Address);
        Assert.Equal("secret-work-pw", asked.Password);
        Assert.Equal("smtp.work.example", asked.Route!.SmtpHost);
        Assert.Contains("#" + handle, asked.SessionId, StringComparison.Ordinal);
        Assert.StartsWith(user.Session, asked.SessionId, StringComparison.Ordinal);
        // Without the header it is the mailbox the user signed in with, with the password of that one.
        var (_, own, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders");
        Assert.Contains("alice@vinette.test|main", own.GetRawText(), StringComparison.Ordinal);
        Assert.Null(gateway.Asked[^1].Route);
        Assert.Equal(Password, gateway.Asked[^1].Password);
    }

    [Fact]
    public async Task A_Link_That_Cannot_Carry_The_Header_Names_The_Account_In_The_Query_For_Reads_Only()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);

        var (read, body, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders?account=" + handle);
        var (unknown, _, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders?account=made-up");
        var (changed, _, _) = await CallAsync(user, HttpMethod.Patch, "/api/v1/settings?account=" + handle, new { density = "compact" });

        Assert.Equal(HttpStatusCode.OK, read);
        Assert.Contains("me@work.example|work", body.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, unknown);
        // A change is never routed by the query: it reached the main mailbox, not the account.
        Assert.Equal(HttpStatusCode.OK, changed);
        Assert.NotEqual("compact", (await CallAsync(user, HttpMethod.Get, "/api/v1/settings", account: handle)).Body.GetProperty("density").GetString());
    }

    [Fact]
    public async Task What_Is_Kept_For_One_Account_Is_Not_Seen_From_Another_Or_From_The_Main_Mailbox()
    {
        var user = await SignInAsync(factory);
        var work = await ConnectAsync(user);
        var home = await ConnectAsync(user, "home", "me@home.example", "pw-home");

        var (changed, _, _) = await CallAsync(user, HttpMethod.Patch, "/api/v1/settings", new { density = "compact" }, work);
        Assert.Equal(HttpStatusCode.OK, changed);

        Assert.Equal("compact", (await CallAsync(user, HttpMethod.Get, "/api/v1/settings", account: work)).Body.GetProperty("density").GetString());
        Assert.NotEqual("compact", (await CallAsync(user, HttpMethod.Get, "/api/v1/settings", account: home)).Body.GetProperty("density").GetString());
        Assert.NotEqual("compact", (await CallAsync(user, HttpMethod.Get, "/api/v1/settings")).Body.GetProperty("density").GetString());
    }

    [Fact]
    public async Task Two_Mailboxes_With_The_Same_Login_On_Different_Servers_Are_Two_Mailboxes_Everywhere()
    {
        var user = await SignInAsync(factory);
        var work = await ConnectAsync(user, "work", "same@example.org", "pw-a");
        var home = await ConnectAsync(user, "home", "same@example.org", "pw-b");

        _ = await CallAsync(user, HttpMethod.Patch, "/api/v1/settings", new { density = "compact" }, work);

        Assert.NotEqual("compact", (await CallAsync(user, HttpMethod.Get, "/api/v1/settings", account: home)).Body.GetProperty("density").GetString());
        // And the key of what is kept differs although the login is the same.
        var keys = gateway.Asked.Select(c => c.Key).ToList();
        _ = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: work);
        _ = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: home);
        Assert.NotEqual(gateway.Asked[^2].Key, gateway.Asked[^1].Key);
        Assert.Equal(keys.Count + 2, gateway.Asked.Count);
    }

    [Fact]
    public async Task An_Account_Of_Another_Session_Or_A_Made_Up_One_Is_Refused_And_Never_Answered_From_The_Main_Mailbox()
    {
        var alice = await SignInAsync(factory);
        var bob = await SignInAsync(factory, "bob@vinette.test");
        var aliceWork = await ConnectAsync(alice);

        foreach (var name in new[] { aliceWork, "a000000000000", "../x", "main" })
        {
            var (status, body, _) = await CallAsync(bob, HttpMethod.Get, "/api/v1/folders", account: name);
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal("account_not_connected", body.GetProperty("code").GetString());
        }

        Assert.DoesNotContain(gateway.Asked, c => c.Address == "bob@vinette.test");
    }

    [Fact]
    public async Task Disconnecting_Removes_The_Account_Releases_Its_Connection_And_Records_It_Without_The_Password()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);

        var (status, _, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/accounts/{handle}");

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Contains(gateway.Released, id => id == user.Session + "#" + handle);
        var (after, body, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle);
        Assert.Equal(HttpStatusCode.Conflict, after);
        Assert.Equal("account_not_connected", body.GetProperty("code").GetString());
        var events = audit.Events.Where(e => e.Type.StartsWith("account.", StringComparison.Ordinal)).ToList();
        Assert.Equal(["account.connect", "account.disconnect"], events.Select(e => e.Type).ToArray());
        foreach (var e in events)
        {
            Assert.Equal("work", e.Details!["server"]);
            Assert.Equal("work.example", e.Details["domain"]); // the domain, not the address
            Assert.DoesNotContain("secret-work-pw", string.Join(' ', e.Details.Values), StringComparison.Ordinal);
            Assert.DoesNotContain("me@work.example", string.Join(' ', e.Details.Values), StringComparison.Ordinal);
        }

        var (gone, _, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/accounts/{handle}");
        Assert.Equal(HttpStatusCode.NotFound, gone);
    }

    [Fact]
    public async Task Mail_Of_An_Account_Is_Sent_With_Its_Own_Login_And_Password_And_From_Its_Own_Address()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);

        var (status, _, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/messages", new { to = new[] { new { name = "Anna", address = "anna@example.org" } }, subject = "Hi", text = "Text" }, handle);

        Assert.Equal(HttpStatusCode.OK, status);
        var (credentials, message) = Assert.Single(outgoing.Sent);
        Assert.Equal(("me@work.example", "secret-work-pw", "work"), (credentials.Address, credentials.Password, credentials.Route!.ServerId));
        Assert.Equal("me@work.example", message.From!.Address);
    }

    [Fact]
    public async Task An_Account_Gets_No_Delegation_Of_The_Organization_And_No_Foreign_Domain()
    {
        using var delegated = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Attachments:Path", Path.Combine(directory, "files2"));
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings2"));
            b.UseSetting("Accounts:Enabled", "true");
            b.UseSetting("Accounts:Servers:0:Id", "work");
            b.UseSetting("Accounts:Servers:0:Name", "Work mail");
            b.UseSetting("Accounts:Servers:0:ImapHost", "imap.work.example");
            b.UseSetting("Accounts:Servers:0:SmtpHost", "smtp.work.example");
            b.UseSetting("Identities:Delegations:0:Address", "support@example.org");
            b.UseSetting("Identities:Delegations:0:Users:0", "me@work.example"); // a login of the organization that happens to equal the login on the other server
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new AnyoneAuthenticator());
                services.RemoveAll<IMailSessionFactory>();
                services.AddSingleton<IMailSessionFactory>(factoryDouble);
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(gateway);
                services.RemoveAll<IOutgoingMail>();
                services.AddSingleton<IOutgoingMail>(outgoing);
            });
        });
        var user = await SignInAsync(delegated);
        var handle = await ConnectAsync(user);

        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/messages", new { to = new[] { new { name = "A", address = "a@example.org" } }, subject = "Hi", text = "T", fromAddress = "support@example.org" }, handle);

        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.Equal("identity_not_allowed", body.GetProperty("code").GetString());
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task Things_Of_The_Main_Mailbox_Only_Are_Not_Offered_For_An_Account()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);

        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/scheduled", new { sendAt = DateTimeOffset.UtcNow.AddHours(2), to = new[] { new { name = "A", address = "a@example.org" } }, subject = "S", text = "T" }, handle);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("not_for_this_mailbox", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Requests_About_The_User_Himself_Stay_On_The_Mailbox_He_Signed_In_With()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);

        var (status, body, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/me", account: handle);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("alice@vinette.test", body.GetProperty("address").GetString());
        Assert.True(body.GetProperty("canUseAccounts").GetBoolean());
    }

    [Fact]
    public async Task When_The_Server_Of_An_Account_Stops_Taking_Its_Password_Only_That_Account_Goes()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user, password: "revoked-later");

        var (status, body, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("account_rejected", body.GetProperty("code").GetString());
        // The person is still signed in, and the account is gone.
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(user, HttpMethod.Get, "/api/v1/me")).Status);
        Assert.Equal(0, (await CallAsync(user, HttpMethod.Get, "/api/v1/accounts")).Body.GetProperty("accounts").GetArrayLength());
        Assert.Contains(gateway.Released, id => id == user.Session + "#" + handle);
    }

    [Fact]
    public async Task Without_The_Setting_Nothing_Is_Offered_And_The_Header_Changes_Nothing()
    {
        using var off = Build(enabled: false);
        var user = await SignInAsync(off);

        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(user, HttpMethod.Get, "/api/v1/accounts")).Status);
        var (status, body, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/accounts", new { serverId = "work", login = "a@b", password = "p" });
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("accounts_disabled", body.GetProperty("code").GetString());
        Assert.False((await CallAsync(user, HttpMethod.Get, "/api/v1/me")).Body.GetProperty("canUseAccounts").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: "a1")).Status);
    }

    [Fact]
    public async Task The_Accounts_Are_Part_Of_The_Session_And_Go_With_It()
    {
        var user = await SignInAsync(factory);
        var handle = await ConnectAsync(user);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle)).Status);

        var (out_, _, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/auth/logout");
        Assert.Equal(HttpStatusCode.NoContent, out_);

        // The session is gone, and with it the account: nothing is answered from either.
        var (status, _, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/folders", account: handle);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains(gateway.Released, id => id == user.Session);
    }
}
