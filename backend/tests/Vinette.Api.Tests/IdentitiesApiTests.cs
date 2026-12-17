using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>Addresses «From» (VIN-209): which a user may add, and that a message goes out from the mailbox or from a saved address only.</summary>
public sealed class IdentitiesApiTests : IDisposable
{
    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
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

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-identities-api-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOutgoing outgoing = new();
    private readonly WebApplicationFactory<Program> factory;

    public IdentitiesApiTests() =>
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.UseSetting("Attachments:Path", Path.Combine(directory, "files"));
            b.UseSetting("Identities:AllowedDomains:0", "other.test");
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
                services.RemoveAll<IOutgoingMail>();
                services.AddSingleton<IOutgoingMail>(outgoing);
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

    private sealed record User(HttpClient Http, string Session);

    private async Task<User> SignInAsync(string address = "alice@vinette.test")
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address, password = "pw", rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(User user, HttpMethod method, string url, object body)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> SaveIdentitiesAsync(User user, params (string Address, string Name)[] list) =>
        CallAsync(user, HttpMethod.Patch, "/api/v1/settings", new { identities = list.Select(i => new { address = i.Address, name = i.Name }) });

    private static Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(User user, string? from) =>
        CallAsync(user, HttpMethod.Post, "/api/v1/messages", new
        {
            fromAddress = from,
            fromName = "Алиса",
            to = new[] { new { name = "", address = "anna@example.org" } },
            subject = "Привет",
            text = "Текст",
        });

    [Fact]
    public async Task An_Address_On_The_Domain_Of_The_Mailbox_Is_Saved_With_Its_Name()
    {
        var user = await SignInAsync();

        var (status, body) = await SaveIdentitiesAsync(user, ("Sales@Vinette.test", "  Отдел продаж "));

        Assert.Equal(HttpStatusCode.OK, status);
        var saved = Assert.Single(body.GetProperty("identities").EnumerateArray());
        Assert.Equal("Sales@Vinette.test", saved.GetProperty("address").GetString());
        Assert.Equal("Отдел продаж", saved.GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_Address_On_A_Configured_Domain_Is_Allowed_And_One_On_Another_Domain_Is_Not()
    {
        var user = await SignInAsync();

        var (allowed, _) = await SaveIdentitiesAsync(user, ("a@other.test", ""));
        var (refused, body) = await SaveIdentitiesAsync(user, ("a@evil.test", ""));

        Assert.Equal(HttpStatusCode.OK, allowed);
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal("identity_not_allowed", body.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("two@@vinette.test")]
    [InlineData("sp ace@vinette.test")]
    [InlineData("<x@vinette.test>")]
    public async Task What_Is_Not_An_Address_Is_Refused(string address)
    {
        var user = await SignInAsync();

        var (status, _) = await SaveIdentitiesAsync(user, (address, ""));

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task The_Mailbox_Itself_Is_Not_Kept_In_The_List_And_Repeats_Are_Refused()
    {
        var user = await SignInAsync();

        var (_, own) = await SaveIdentitiesAsync(user, ("ALICE@vinette.test", ""));
        var (status, _) = await SaveIdentitiesAsync(user, ("a@vinette.test", ""), ("A@vinette.test", ""));

        Assert.Empty(own.GetProperty("identities").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task A_Message_Goes_From_The_Mailbox_Unless_A_Saved_Address_Is_Chosen()
    {
        var user = await SignInAsync();
        await SaveIdentitiesAsync(user, ("sales@vinette.test", ""));

        var (plain, _) = await SendAsync(user, null);
        var (own, _) = await SendAsync(user, "ALICE@vinette.test");
        var (alias, _) = await SendAsync(user, "Sales@vinette.test");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK], [plain, own, alias]);
        Assert.Equal(["alice@vinette.test", "alice@vinette.test", "sales@vinette.test"], outgoing.Sent.Select(m => m.From.Address));
    }

    [Fact]
    public async Task An_Address_That_Is_Not_Saved_Cannot_Be_Used_As_The_Sender()
    {
        var user = await SignInAsync();

        var (status, body) = await SendAsync(user, "ceo@vinette.test");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("identity_not_allowed", body.GetProperty("code").GetString());
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task Another_Users_Saved_Address_Is_Not_Yours()
    {
        var alice = await SignInAsync();
        var bob = await SignInAsync("bob@vinette.test");
        await SaveIdentitiesAsync(alice, ("sales@vinette.test", ""));

        var (status, _) = await SendAsync(bob, "sales@vinette.test");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task A_Scheduled_Message_And_A_Draft_Check_The_Sender_Too()
    {
        var user = await SignInAsync();
        var to = new[] { new { name = "", address = "anna@example.org" } };

        var (scheduled, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/scheduled", new { sendAt = DateTimeOffset.UtcNow.AddDays(1), fromAddress = "ceo@vinette.test", to, subject = "x", text = "y" });
        var (draft, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/drafts", new { fromAddress = "ceo@vinette.test", to, subject = "x", text = "y" });

        Assert.Equal(HttpStatusCode.BadRequest, scheduled);
        Assert.Equal(HttpStatusCode.BadRequest, draft);
    }
}
