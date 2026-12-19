using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Push;

namespace Vinette.Api.Tests;

/// <summary>The call to a push service (VIN-250): what is sent, what is not, and what the answers mean.</summary>
public sealed class PushSenderTests
{
    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class Handler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken));
            return new HttpResponseMessage(status);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (PushSender Sender, Handler Handler, FakeTimeProvider Time, PushSubscriptionEntry Device) Make(HttpStatusCode status = HttpStatusCode.Created, TimeSpan? minInterval = null)
    {
        var (priv, pub) = WebPushCryptoTests.NewVapidKeys();
        var options = Options.Create(new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "mailto:admin@example.org", MinInterval = minInterval ?? TimeSpan.FromSeconds(30) });
        var handler = new Handler(status);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
        var sender = new PushSender(options, time, new HttpClient(handler));
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        var device = new PushSubscriptionEntry(
            "d1",
            "https://push.example.net/send/secret-capability",
            WebPushCrypto.Base64Url([0x04, .. p.Q.X!, .. p.Q.Y!]),
            WebPushCrypto.Base64Url(RandomNumberGenerator.GetBytes(16)),
            "Test",
            time.GetUtcNow());
        return (sender, handler, time, device);
    }

    [Fact]
    public async Task The_Message_Is_Encrypted_Signed_And_Carries_Nothing_Of_The_Mail()
    {
        var (sender, handler, _, device) = Make();

        var outcome = await sender.SendNewMailAsync(device, Token);

        Assert.Equal(PushOutcome.Sent, outcome);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(device.Endpoint, request.RequestUri!.ToString());
        Assert.Contains("aes128gcm", request.Content!.Headers.ContentEncoding);
        Assert.StartsWith("vapid t=", request.Headers.GetValues("Authorization").Single(), StringComparison.Ordinal);
        Assert.Equal("3600", request.Headers.GetValues("TTL").Single());
        Assert.NotNull(request.Headers.GetValues("Urgency").Single());
        var body = handler.Bodies[0];
        // salt, record size, key id length and the sender's key, then one record of the few bytes of the message: nothing readable
        Assert.Equal(16 + 4 + 1 + 65 + "{\"t\":\"mail\"}".Length + 1 + 16, body.Length);
        Assert.DoesNotContain("mail", Encoding.Latin1.GetString(body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Burst_Of_Mail_Is_One_Push_Per_Device()
    {
        var (sender, handler, time, device) = Make();

        Assert.Equal(PushOutcome.Sent, await sender.SendNewMailAsync(device, Token));
        Assert.Equal(PushOutcome.Skipped, await sender.SendNewMailAsync(device, Token));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(PushOutcome.Sent, await sender.SendNewMailAsync(device, Token));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_Subscription_The_Service_Does_Not_Know_Any_More_Is_Reported_As_Gone(HttpStatusCode status)
    {
        var (sender, _, _, device) = Make(status);

        Assert.Equal(PushOutcome.Gone, await sender.SendNewMailAsync(device, Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Another_Refusal_Keeps_The_Subscription(HttpStatusCode status)
    {
        var (sender, _, _, device) = Make(status);

        Assert.Equal(PushOutcome.Failed, await sender.SendNewMailAsync(device, Token));
    }

    [Theory]
    [InlineData("http://push.example.net/x")]
    [InlineData("https://127.0.0.1/x")]
    [InlineData("https://push.example.net:8443/x")]
    public async Task An_Address_That_Is_Not_Allowed_Is_Not_Called_Even_If_It_Got_Into_The_Store(string endpoint)
    {
        var (sender, handler, _, device) = Make();

        Assert.Equal(PushOutcome.Failed, await sender.SendNewMailAsync(device with { Endpoint = endpoint }, Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Keys_That_Are_Broken_Are_Not_Sent_With()
    {
        var (sender, handler, _, device) = Make();

        Assert.Equal(PushOutcome.Failed, await sender.SendNewMailAsync(device with { P256dh = "AAAA" }, Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Push_Is_Off_Without_A_Valid_Key()
    {
        using var sender = new PushSender(Options.Create(new PushOptions { Enabled = true, Subject = "mailto:a@b.c" }), TimeProvider.System, new HttpClient(new Handler(HttpStatusCode.Created)));

        Assert.False(sender.Enabled);
    }
}
