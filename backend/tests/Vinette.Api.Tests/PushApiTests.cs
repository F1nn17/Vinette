using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Push;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

/// <summary>The push endpoints through the real application (VIN-250): the state, subscribing, the limits, unsubscribing, and what the audit log holds (never an address or a key).</summary>
public sealed class PushApiTests : IDisposable
{
    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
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

    private sealed class MemoryStore : IPushSubscriptionStore
    {
        public Dictionary<string, IReadOnlyList<PushSubscriptionEntry>> Documents { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<PushSubscriptionEntry>> GetAsync(string mailbox, CancellationToken cancellationToken) =>
            Task.FromResult(Documents.TryGetValue(mailbox, out var list) ? list : []);

        public Task<IReadOnlyList<PushSubscriptionEntry>> UpdateAsync(string mailbox, Func<IReadOnlyList<PushSubscriptionEntry>, IReadOnlyList<PushSubscriptionEntry>> change, CancellationToken cancellationToken)
        {
            Documents[mailbox] = change(Documents.TryGetValue(mailbox, out var list) ? list : []);
            return Task.FromResult(Documents[mailbox]);
        }
    }

    private sealed class OnSender(bool enabled) : IPushSender
    {
        public bool Enabled => enabled;

        public Task<PushOutcome> SendNewMailAsync(PushSubscriptionEntry subscription, CancellationToken cancellationToken) => Task.FromResult(PushOutcome.Sent);
    }

    private readonly MemoryStore store = new();
    private readonly Recorder audit = new();
    private readonly string publicKey;
    private readonly WebApplicationFactory<Program> factory;

    public PushApiTests() => factory = Build(enabled: true, out publicKey);

    private WebApplicationFactory<Program> Build(bool enabled, out string pub)
    {
        var (priv, pubKey) = WebPushCryptoTests.NewVapidKeys();
        pub = pubKey;
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Push:Enabled", enabled ? "true" : "false");
            b.UseSetting("Push:VapidPrivateKey", priv);
            b.UseSetting("Push:VapidPublicKey", pubKey);
            b.UseSetting("Push:Subject", "mailto:admin@example.org");
            b.UseSetting("Push:MaxSubscriptionsPerMailbox", "2");
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
                services.RemoveAll<IPushSubscriptionStore>();
                services.AddSingleton<IPushSubscriptionStore>(store);
                services.RemoveAll<IPushSender>();
                services.AddSingleton<IPushSender>(new OnSender(enabled));
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
            });
        });
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private sealed record User(HttpClient Http, string Session);

    private static async Task<User> SignInAsync(WebApplicationFactory<Program> f, string address = "alice@vinette.test")
    {
        var http = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address, password = "pw", rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(User user, HttpMethod method, string url, object? body = null)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static object Device(string host = "push.example.net", string path = "a", string label = "Firefox") 
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        return new
        {
            endpoint = $"https://{host}/send/{path}",
            p256dh = WebPushCrypto.Base64Url([0x04, .. p.Q.X!, .. p.Q.Y!]),
            auth = WebPushCrypto.Base64Url(RandomNumberGenerator.GetBytes(16)),
            label,
        };
    }

    [Fact]
    public async Task The_State_Gives_The_Public_Key_And_The_Devices_Without_Their_Addresses()
    {
        var user = await SignInAsync(factory);
        await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", Device(path: "secret-capability"));

        var (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/push");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("enabled").GetBoolean());
        Assert.Equal(publicKey, body.GetProperty("publicKey").GetString());
        var device = Assert.Single(body.GetProperty("devices").EnumerateArray());
        Assert.Equal("Firefox", device.GetProperty("label").GetString());
        Assert.DoesNotContain("secret-capability", body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("p256dh", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Where_Push_Is_Off_The_State_Says_So_And_Subscribing_Is_404()
    {
        using var off = Build(enabled: false, out _);
        var user = await SignInAsync(off);

        var (_, state) = await CallAsync(user, HttpMethod.Get, "/api/v1/push");
        var (status, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", Device());

        Assert.False(state.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("publicKey").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("push_disabled", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Push_Needs_A_Session()
    {
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await http.GetAsync(new Uri("/api/v1/push", UriKind.Relative), Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("http://push.example.net/a")]
    [InlineData("https://127.0.0.1/a")]
    [InlineData("https://localhost/a")]
    [InlineData("https://push.example.net:8443/a")]
    public async Task A_Device_That_Is_Not_A_Public_Https_Service_Is_Refused(string endpoint)
    {
        var user = await SignInAsync(factory);
        var good = Device();

        var (status, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", new { endpoint, p256dh = ((dynamic)good).p256dh, auth = ((dynamic)good).auth });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("push_subscription_invalid", body.GetProperty("code").GetString());
        Assert.Empty(store.Documents);
    }

    [Fact]
    public async Task Keys_That_Are_Not_A_Browsers_Are_Refused()
    {
        var user = await SignInAsync(factory);

        var (s1, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", new { endpoint = "https://push.example.net/a", p256dh = "AAAA", auth = WebPushCrypto.Base64Url(new byte[16]) });
        var good = Device();
        var (s2, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", new { endpoint = "https://push.example.net/a", p256dh = ((dynamic)good).p256dh, auth = "AAAA" });

        Assert.Equal(HttpStatusCode.BadRequest, s1);
        Assert.Equal(HttpStatusCode.BadRequest, s2);
    }

    [Fact]
    public async Task The_Same_Device_Again_Replaces_Its_Entry_And_There_Is_A_Limit_Of_Devices()
    {
        var user = await SignInAsync(factory);

        await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", Device(path: "one"));
        await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", Device(path: "one")); // the same endpoint
        var (second, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", Device(path: "two"));
        var (third, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", Device(path: "three"));

        Assert.Equal(HttpStatusCode.Created, second);
        Assert.Equal(HttpStatusCode.Conflict, third);
        Assert.Equal("too_many_push_devices", body.GetProperty("code").GetString());
        Assert.Equal(2, store.Documents["alice@vinette.test"].Count);
    }

    [Fact]
    public async Task A_Device_Is_Removed_By_Its_Id_And_Only_From_Its_Own_Mailbox()
    {
        var alice = await SignInAsync(factory);
        var bob = await SignInAsync(factory, "bob@vinette.test");
        var (_, created) = await CallAsync(alice, HttpMethod.Post, "/api/v1/push/subscriptions", Device());
        var id = created.GetProperty("id").GetString();

        var (others, _) = await CallAsync(bob, HttpMethod.Delete, $"/api/v1/push/subscriptions/{id}");
        var (own, _) = await CallAsync(alice, HttpMethod.Delete, $"/api/v1/push/subscriptions/{id}");
        var (again, _) = await CallAsync(alice, HttpMethod.Delete, $"/api/v1/push/subscriptions/{id}");

        Assert.Equal(HttpStatusCode.NotFound, others);
        Assert.Equal(HttpStatusCode.NoContent, own);
        Assert.Equal(HttpStatusCode.NotFound, again);
        Assert.Empty(store.Documents["alice@vinette.test"]);
    }

    [Fact]
    public async Task The_Audit_Log_Records_That_It_Happened_And_Nothing_Of_The_Device()
    {
        var user = await SignInAsync(factory);
        var device = Device(path: "capability-url-secret");
        var (_, created) = await CallAsync(user, HttpMethod.Post, "/api/v1/push/subscriptions", device);
        await CallAsync(user, HttpMethod.Delete, $"/api/v1/push/subscriptions/{created.GetProperty("id").GetString()}");

        var types = audit.Events.Select(e => e.Type).ToList();
        Assert.Contains("push.subscribe", types);
        Assert.Contains("push.unsubscribe", types);
        var text = JsonSerializer.Serialize(audit.Events.Where(e => e.Type.StartsWith("push.", StringComparison.Ordinal)));
        Assert.DoesNotContain("capability-url-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain(((dynamic)device).p256dh, text, StringComparison.Ordinal);
        Assert.DoesNotContain(((dynamic)device).auth, text, StringComparison.Ordinal);
    }
}
