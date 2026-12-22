using System.Net;
using System.Net.Http.Json;
using System.Reflection;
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
/// Postponing mail and reminders (VIN-221) through the real application, without Docker: what the endpoints refuse and with which code, and what they hand to
/// the mail session. How the server side works is in <see cref="SnoozeApiTests"/>, against a real Dovecot.
/// </summary>
public sealed class SnoozeEndpointsTests : IDisposable
{
    private const string Password = "pw";
    private const string Address = "alice@vinette.test";
    private static readonly string Id = new MessageId("INBOX", 1, 7).ToString();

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

    private sealed class Gateway(IMailSession session) : IMailGateway
    {
        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true) =>
            command(session, cancellationToken);

        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static MailFolderInfo Folder(string path, FolderRole role) => new(path, path, null, role, true, 0, 0, true);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-snooze-endpoints-" + Guid.NewGuid().ToString("N"));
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

    private async Task<(HttpClient Http, string Session)> SignInAsync(Dictionary<string, Func<object?[], object?>> members)
    {
        var session = SessionDouble.Create(members);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", directory);
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new AnyoneAuthenticator());
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(new Gateway(session));
            });
        });
        factories.Add(factory);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return (http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync((HttpClient Http, string Session) user, string url, object? body)
    {
        using var response = await CsrfClient.SendAsync(user.Http, HttpMethod.Post, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    [Fact]
    public async Task Snoozing_Refuses_A_Bad_Request_With_A_Code()
    {
        var user = await SignInAsync([]);
        var later = DateTimeOffset.UtcNow.AddDays(1);

        foreach (var body in new object?[]
        {
            new { },
            new { ids = Array.Empty<string>(), until = later },
            new { ids = new[] { Id } },
            new { ids = new[] { Id }, until = DateTimeOffset.UtcNow.AddDays(-1) },
            new { ids = new[] { Id }, until = DateTimeOffset.UtcNow.AddDays(400) },
            new { ids = new[] { "not-an-id" }, until = later },
            new { ids = new[] { Id, new MessageId("Other", 1, 2).ToString() }, until = later },
        })
        {
            var (status, problem) = await PostAsync(user, "/api/v1/messages/snooze", body);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("bad_request", problem.GetProperty("code").GetString());
        }

        var (conflict, conflictBody) = await PostAsync(user, "/api/v1/messages/snooze", new { ids = new[] { new MessageId(SnoozeNames.Folder, 1, 2).ToString() }, until = later });
        Assert.Equal(HttpStatusCode.Conflict, conflict);
        Assert.Equal("conflict", conflictBody.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Snoozing_Hands_The_Messages_And_The_Time_To_The_Session()
    {
        var seen = new List<(IReadOnlyList<MessageId> Ids, DateTimeOffset Until)>();
        var user = await SignInAsync(new()
        {
            ["SnoozeMessagesAsync"] = a =>
            {
                seen.Add(((IReadOnlyList<MessageId>)a[0]!, (DateTimeOffset)a[1]!));
                return Task.FromResult((IReadOnlyList<MessageId>)(IReadOnlyList<MessageId>)a[0]!);
            },
        });
        var until = DateTimeOffset.UtcNow.AddDays(2);

        var (status, body) = await PostAsync(user, "/api/v1/messages/snooze", new { ids = new[] { Id }, until });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, body.GetProperty("snoozed").GetInt32());
        Assert.Equal(new MessageId("INBOX", 1, 7), Assert.Single(Assert.Single(seen).Ids));
    }

    [Fact]
    public async Task Too_Many_Postponed_Messages_Is_A_Conflict_With_Its_Own_Code()
    {
        var user = await SignInAsync(new() { ["SnoozeMessagesAsync"] = _ => throw new TooManySnoozesException() });

        var (status, body) = await PostAsync(user, "/api/v1/messages/snooze", new { ids = new[] { Id }, until = DateTimeOffset.UtcNow.AddDays(1) });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("too_many_snoozed", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_Reminder_Needs_Days_In_Range_And_A_Sent_Message()
    {
        var reminded = new List<DateTimeOffset>();
        var user = await SignInAsync(new()
        {
            ["GetFoldersAsync"] = _ => Task.FromResult((IReadOnlyList<MailFolderInfo>)[Folder("INBOX", FolderRole.Inbox), Folder("Sent", FolderRole.Sent)]),
            ["SetReminderAsync"] = a =>
            {
                reminded.Add((DateTimeOffset)a[1]!);
                return Task.CompletedTask;
            },
        });
        var inbox = Uri.EscapeDataString(Id);
        var sent = Uri.EscapeDataString(new MessageId("Sent", 1, 3).ToString());

        foreach (var body in new object?[] { new { days = 0 }, new { days = 31 }, new { } })
        {
            var (status, problem) = await PostAsync(user, $"/api/v1/messages/{sent}/remind", body);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("bad_request", problem.GetProperty("code").GetString());
        }

        var (notSent, notSentBody) = await PostAsync(user, $"/api/v1/messages/{inbox}/remind", new { days = 3 });
        Assert.Equal(HttpStatusCode.Conflict, notSent);
        Assert.Equal("not_in_sent", notSentBody.GetProperty("code").GetString());
        Assert.Empty(reminded);

        var (ok, okBody) = await PostAsync(user, $"/api/v1/messages/{sent}/remind", new { days = 3 });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(reminded.Single(), okBody.GetProperty("at").GetDateTimeOffset());
        Assert.InRange(reminded.Single(), DateTimeOffset.UtcNow.AddDays(2.9), DateTimeOffset.UtcNow.AddDays(3.1));
    }

    [Fact]
    public async Task Waking_Reports_What_Came_Back_And_Is_Not_Cached()
    {
        string? sentFolder = null;
        var user = await SignInAsync(new()
        {
            ["GetFoldersAsync"] = _ => Task.FromResult((IReadOnlyList<MailFolderInfo>)[Folder("INBOX", FolderRole.Inbox), Folder("Sent", FolderRole.Sent)]),
            ["WakeDueAsync"] = a =>
            {
                sentFolder = (string?)a[1];
                return Task.FromResult(new WakeResult(2, 1));
            },
        });

        using var response = await CsrfClient.SendAsync(user.Http, HttpMethod.Post, "/api/v1/snooze/wake", Token, null, user.Session);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.GetProperty("woken").GetInt32());
        Assert.Equal(1, body.GetProperty("reminded").GetInt32());
        Assert.Equal("Sent", sentFolder);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
    }
}
