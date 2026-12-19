using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MimeKit;
using Vinette.Api.Auth;
using Vinette.Api.Push;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// Push about new mail against a real Dovecot (VIN-250): a mailbox with a device subscribed is followed while its session lives, mail that arrives in the inbox sends one wake-up
/// to the device, a gone device is forgotten, and when the session ends the mailbox is let go. The push service is a stand-in that records what it was asked.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class PushWatchIntegrationTests(DovecotFixture dovecot) : IDisposable
{
    private sealed class MemoryStore : IPushSubscriptionStore
    {
        private readonly ConcurrentDictionary<string, IReadOnlyList<PushSubscriptionEntry>> documents = new(StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<PushSubscriptionEntry>> GetAsync(string mailbox, CancellationToken cancellationToken) =>
            Task.FromResult(documents.TryGetValue(mailbox, out var list) ? list : []);

        public Task<IReadOnlyList<PushSubscriptionEntry>> UpdateAsync(string mailbox, Func<IReadOnlyList<PushSubscriptionEntry>, IReadOnlyList<PushSubscriptionEntry>> change, CancellationToken cancellationToken) =>
            Task.FromResult(documents[mailbox] = change(documents.TryGetValue(mailbox, out var list) ? list : []));
    }

    private sealed class RecordingSender : IPushSender
    {
        public ConcurrentQueue<string> Sent { get; } = new();

        public PushOutcome Answer { get; set; } = PushOutcome.Sent;

        public bool Enabled => true;

        public Task<PushOutcome> SendNewMailAsync(PushSubscriptionEntry subscription, CancellationToken cancellationToken)
        {
            Sent.Enqueue(subscription.Id);
            return Task.FromResult(Answer);
        }
    }

    private readonly MemoryStore store = new();
    private readonly RecordingSender sender = new();
    private readonly List<WebApplicationFactory<Program>> factories = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(45);

    public void Dispose() => factories.ForEach(f => f.Dispose());

    private WebApplicationFactory<Program> Start()
    {
        var (priv, pub) = WebPushCryptoTests.NewVapidKeys();
        var web = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Imap:Host", dovecot.Host);
            b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Imap:Security", "None");
            b.UseSetting("Imap:IdleGrace", "00:00:01");
            b.UseSetting("Push:Enabled", "true");
            b.UseSetting("Push:VapidPrivateKey", priv);
            b.UseSetting("Push:VapidPublicKey", pub);
            b.UseSetting("Push:Subject", "mailto:admin@example.org");
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPushSubscriptionStore>();
                services.AddSingleton<IPushSubscriptionStore>(store);
                services.RemoveAll<IPushSender>();
                services.AddSingleton<IPushSender>(sender);
            });
        });
        factories.Add(web);
        return web;
    }

    private sealed record User(MailAccount Account, HttpClient Http, string Session);

    private async Task<User> SignInAsync(WebApplicationFactory<Program> web)
    {
        var account = await dovecot.CreateAccountAsync($"push{Guid.NewGuid():N}"[..14], Token);
        var http = web.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return new User(account, http, cookie[(SessionCookie.Name.Length + 1)..]);
    }

    private static async Task<string> SubscribeAsync(User user, string path = "device")
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        using var response = await CsrfClient.SendAsync(user.Http, HttpMethod.Post, "/api/v1/push/subscriptions", Token, JsonContent.Create(new
        {
            endpoint = $"https://push.example.net/send/{path}",
            p256dh = WebPushCrypto.Base64Url([0x04, .. p.Q.X!, .. p.Q.Y!]),
            auth = WebPushCrypto.Base64Url(RandomNumberGenerator.GetBytes(16)),
            label = "Test",
        }), user.Session);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PushDeviceDto>(Token))!.Id;
    }

    private async Task DeliverAsync(MailAccount to, string subject = "Hello")
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Anna", "anna@vinette.test"));
        message.To.Add(MailboxAddress.Parse(to.Address));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = "Hi" };
        using var smtp = new SmtpClient { LocalDomain = "client.vinette.test" };
        await smtp.ConnectAsync(dovecot.Host, dovecot.SmtpPort, SecureSocketOptions.None, Token);
        await smtp.SendAsync(new MailKit.SendRequest(message), Token);
        await smtp.DisconnectAsync(quit: true, Token);
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(250, Token);
        }

        return condition();
    }

    [Fact]
    public async Task Mail_That_Arrives_Sends_A_Wake_Up_To_The_Subscribed_Device_While_The_Session_Lives()
    {
        var web = Start();
        var user = await SignInAsync(web);
        var id = await SubscribeAsync(user);
        await Task.Delay(2000, Token); // the watching connection settles into its wait

        await DeliverAsync(user.Account);

        Assert.True(await WaitForAsync(() => !sender.Sent.IsEmpty, Long));
        Assert.Equal(id, sender.Sent.First());
        Assert.Equal(1, web.Services.GetRequiredService<PushWatchService>().Count);
    }

    [Fact]
    public async Task A_Device_The_Push_Service_Does_Not_Know_Any_More_Is_Forgotten_And_The_Mailbox_Is_Let_Go()
    {
        var web = Start();
        sender.Answer = PushOutcome.Gone;
        var user = await SignInAsync(web);
        _ = await SubscribeAsync(user);
        await Task.Delay(2000, Token);

        await DeliverAsync(user.Account);

        Assert.True(await WaitForAsync(() => store.GetAsync(user.Account.Address, Token).Result.Count == 0, Long));
        Assert.True(await WaitForAsync(() => web.Services.GetRequiredService<PushWatchService>().Count == 0, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task When_The_Session_Ends_The_Mailbox_Is_Let_Go_And_Mail_Sends_Nothing()
    {
        var web = Start();
        var user = await SignInAsync(web);
        _ = await SubscribeAsync(user);
        var watch = web.Services.GetRequiredService<PushWatchService>();
        Assert.Equal(1, watch.Count);

        using var logout = await CsrfClient.SendAsync(user.Http, HttpMethod.Post, "/api/v1/auth/logout", Token, null, user.Session);
        Assert.True(logout.IsSuccessStatusCode);

        Assert.True(await WaitForAsync(() => watch.Count == 0, TimeSpan.FromSeconds(45)));
        await DeliverAsync(user.Account);
        await Task.Delay(5000, Token);
        Assert.True(sender.Sent.IsEmpty);
    }

    [Fact]
    public async Task A_Mailbox_Without_A_Device_Is_Not_Followed()
    {
        var web = Start();
        var user = await SignInAsync(web);
        var watch = web.Services.GetRequiredService<PushWatchService>();

        await watch.EnsureAsync(user.Account.Address, user.Session, Token);

        Assert.Equal(0, watch.Count);
    }
}
