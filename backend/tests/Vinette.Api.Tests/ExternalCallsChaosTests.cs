using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Api.Pgp;
using Vinette.Api.Push;
using Vinette.Api.Tokens;

namespace Vinette.Api.Tests;

/// <summary>
/// Chaos tests of the calls the server makes on behalf of a user (VIN-284): web hooks, one-click unsubscribe, Web Push and key lookup, each with its own production
/// client (the one that connects only to a public address). The name server never answers, the name points inside, the far server takes the connection and says nothing,
/// and thirty of those at once: every call must end by its own time limit, nothing may be connected to inside the network, and a call that can be answered at once
/// must not wait for the ones that cannot (docs/architecture.md, "External calls: time limits and concurrency").
/// </summary>
public sealed class ExternalCallsChaosTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    /// <summary>The slack a loaded CI runner needs on top of a time limit.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(6);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Dns(Func<string, CancellationToken, Task<IPAddress[]>> answer) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => answer(host, cancellationToken);
    }

    private static Dns Fixed(params string[] addresses) => new((_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray()));

    private static Dns NeverAnswers() => new(async (_, ct) =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return [];
    });

    /// <summary>A server that takes every connection and never writes a byte (a hung far end: the TLS handshake waits for ever).</summary>
    private sealed class Stall : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> held = [];
        private int accepted;

        public Stall()
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var client = await listener.AcceptTcpClientAsync();
                        lock (held)
                        {
                            held.Add(client);
                        }

                        _ = Interlocked.Increment(ref accepted);
                    }
                }
                catch (Exception exception) when (exception is ObjectDisposedException or SocketException or InvalidOperationException)
                {
                    // stopped
                }
            });
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public int Accepted => Volatile.Read(ref accepted);

        public void Dispose()
        {
            listener.Stop();
            lock (held)
            {
                held.ForEach(c => c.Dispose());
            }
        }
    }

    private static ExternalImagesOptions Images(bool allowPrivate = false, params int[] ports) =>
        new() { Enabled = true, AllowPrivateAddresses = allowPrivate, RequestTimeout = Limit, TotalTimeout = Limit * 2, AllowedPorts = ports.Length == 0 ? [443] : ports };

    private static (string Public, string Private) Keys() => WebPushCryptoTests.NewVapidKeys() is var (priv, pub) ? (pub, priv) : default;

    private static PushSubscriptionEntry Device()
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        return new PushSubscriptionEntry("d1", "https://push.example.net/send/capability", WebPushCrypto.Base64Url([0x04, .. p.Q.X!, .. p.Q.Y!]), WebPushCrypto.Base64Url(RandomNumberGenerator.GetBytes(16)), "Test", DateTimeOffset.UtcNow);
    }

    /// <summary>The four callers; each runs one call against the given name server and says whether it was done.</summary>
    public static TheoryData<string> Callers() => ["webhook", "unsubscribe", "push", "wkd"];

    private static async Task<bool> CallAsync(string caller, IDnsResolver dns, ExternalImagesOptions images, Uri? target, CancellationToken cancellationToken)
    {
        switch (caller)
        {
            case "webhook":
                using (var sender = new GuardedWebhookSender(Options.Create(new WebhooksOptions { Enabled = true, Timeout = Limit }), dns, Options.Create(images)))
                {
                    return await sender.SendAsync(target ?? new Uri("https://hooks.example.org/in"), "{}", new Dictionary<string, string>(), cancellationToken);
                }

            case "unsubscribe":
                using (var poster = new UnsubscribePoster(Options.Create(images), dns))
                {
                    return await poster.PostAsync(target ?? new Uri("https://news.example.org/u"), cancellationToken);
                }

            case "push":
                var (pub, priv) = Keys();
                using (var push = new PushSender(Options.Create(new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "mailto:admin@example.org", RequestTimeout = Limit }), dns, Options.Create(images), TimeProvider.System))
                {
                    return await push.SendNewMailAsync(Device(), cancellationToken) is PushOutcome.Sent;
                }

            default:
                using (var wkd = new WkdKeyFinder(Options.Create(new WkdOptions { RequestTimeout = Limit }), Options.Create(images), dns))
                {
                    return (await wkd.FindAsync("joe@example.org", cancellationToken)).Status is WkdStatus.Found;
                }
        }
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task A_Name_Server_That_Never_Answers_Ends_The_Call_By_Its_Time_Limit(string caller)
    {
        var watch = Stopwatch.StartNew();

        var done = await CallAsync(caller, NeverAnswers(), Images(), null, Token);

        Assert.False(done);
        Assert.True(watch.Elapsed < Limit + Slack, $"{caller} took {watch.Elapsed.TotalSeconds:F1} s");
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task The_Caller_Cancelling_Still_Stops_A_Call_That_Waits_For_The_Name_Server(string caller)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        var images = Images();
        images.RequestTimeout = TimeSpan.FromMinutes(5);

        var watch = Stopwatch.StartNew();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CallAsync(caller, NeverAnswers(), images, null, cancel.Token));

        Assert.True(watch.Elapsed < Slack);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.1")]
    [InlineData("172.16.0.9")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    public async Task A_Name_That_Points_Inside_Is_Refused_And_Nothing_Is_Connected_To(string address)
    {
        using var inside = new Stall();
        var target = new Uri($"https://inside.example.org:{inside.Port}/hook");

        foreach (var caller in new[] { "webhook", "unsubscribe" })
        {
            Assert.False(await CallAsync(caller, Fixed(address), Images(false, inside.Port), target, Token), caller);
        }

        Assert.False(await CallAsync("push", Fixed(address), Images(), null, Token));
        Assert.False(await CallAsync("wkd", Fixed(address), Images(), null, Token));
        await Task.Delay(100, Token);
        Assert.Equal(0, inside.Accepted);
    }

    [Fact]
    public async Task A_Name_With_One_Inside_Address_Among_Its_Answers_Is_Not_Used_For_That_Address()
    {
        using var inside = new Stall();
        var target = new Uri($"https://mixed.example.org:{inside.Port}/hook");

        var done = await CallAsync("webhook", Fixed("93.184.216.34", "127.0.0.1"), Images(false, inside.Port), target, Token);

        Assert.False(done); // the public address is not reachable from the test; the loopback one must not be tried instead
        await Task.Delay(100, Token);
        Assert.Equal(0, inside.Accepted);
    }

    [Theory]
    [InlineData("webhook")]
    [InlineData("unsubscribe")]
    public async Task A_Server_That_Takes_The_Connection_And_Says_Nothing_Is_Given_Up_On(string caller)
    {
        using var far = new Stall();
        var target = new Uri($"https://hung.example.org:{far.Port}/hook");
        var watch = Stopwatch.StartNew();

        var done = await CallAsync(caller, Fixed("127.0.0.1"), Images(true, far.Port), target, Token);

        Assert.False(done);
        Assert.True(watch.Elapsed < Limit + Slack, $"took {watch.Elapsed.TotalSeconds:F1} s");
        Assert.True(far.Accepted >= 1, "the call must really have reached the server");
    }

    [Fact]
    public async Task Thirty_Hung_Calls_At_Once_Do_Not_Hold_Back_A_Call_That_Can_Be_Answered()
    {
        using var far = new Stall();
        // The name "gone.example.org" has no address: that call is answered at once, with a failure.
        var dns = new Dns((host, _) => Task.FromResult(host.StartsWith("gone.", StringComparison.Ordinal) ? Array.Empty<IPAddress>() : [IPAddress.Loopback]));
        using var sender = new GuardedWebhookSender(Options.Create(new WebhooksOptions { Enabled = true, Timeout = TimeSpan.FromSeconds(3) }), dns, Options.Create(Images(true, far.Port, 443)));
        var hung = Enumerable.Range(0, 30).Select(_ => sender.SendAsync(new Uri($"https://hung.example.org:{far.Port}/hook"), "{}", new Dictionary<string, string>(), Token)).ToList();
        await Task.Delay(300, Token); // let them all be in flight

        var watch = Stopwatch.StartNew();
        var quick = await sender.SendAsync(new Uri("https://gone.example.org/hook"), "{}", new Dictionary<string, string>(), Token);
        var quickTime = watch.Elapsed;

        Assert.False(quick);
        Assert.True(quickTime < TimeSpan.FromSeconds(2), $"the answerable call waited {quickTime.TotalSeconds:F1} s behind the hung ones");
        Assert.All(await Task.WhenAll(hung), done => Assert.False(done));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3) + Slack);
    }
}
