using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Core.Telemetry;

namespace Vinette.Api.Push;

/// <summary>What a push service answered.</summary>
public enum PushOutcome
{
    /// <summary>The message was accepted.</summary>
    Sent,

    /// <summary>The subscription is gone (404 or 410): the browser unsubscribed or the subscription ran out. It is to be forgotten.</summary>
    Gone,

    /// <summary>Not delivered for another reason (the service is away, refused the request, the address is not allowed). The subscription stays.</summary>
    Failed,

    /// <summary>Skipped: a push went to this device a moment ago.</summary>
    Skipped,
}

/// <summary>Sends the "new mail" wake-up to a browser's push service.</summary>
public interface IPushSender
{
    /// <summary>Whether Web Push is switched on and set up.</summary>
    bool Enabled { get; }

    Task<PushOutcome> SendNewMailAsync(PushSubscriptionEntry subscription, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="IPushSender"/> (VIN-250, ADR-0031). The message carries no mail data at all: only <c>{"t":"mail"}</c>, encrypted for the browser (RFC 8291) and signed
/// as this server (VAPID, RFC 8292), so a push service sees only a blob. The call is made by the server: https only, the port of https, a public address (the name is resolved
/// once and the address checked at the connection: SSRF, DNS rebinding), no redirects, no cookies, a time limit, a small answer. A device is not pushed again within
/// <see cref="PushOptions.MinInterval"/> (a burst of mail is one push).
/// </summary>
public sealed class PushSender : IPushSender, IDisposable
{
    private readonly PushOptions options;
    private readonly HttpClient client;
    private readonly TimeProvider time;
    private readonly (byte[] Private, byte[] Public)? keys;
    private readonly ConcurrentDictionary<string, DateTimeOffset> lastSent = new(StringComparer.Ordinal);

    public PushSender(IOptions<PushOptions> options, IDnsResolver dns, IOptions<ExternalImagesOptions> images, TimeProvider time)
        : this(options, time, CreateClient(options.Value, dns, images.Value.AllowPrivateAddresses ? _ => true : AddressPolicy.IsPublic))
    {
    }

    /// <summary>For tests: the same rules, a client that is given.</summary>
    internal PushSender(IOptions<PushOptions> options, TimeProvider time, HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Value;
        this.time = time;
        this.client = client;
        keys = this.options.Enabled ? this.options.Keys : null;
    }

    public bool Enabled => options.Enabled && keys is not null;

    public async Task<PushOutcome> SendNewMailAsync(PushSubscriptionEntry subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        if (keys is null || !PushEndpointPolicy.IsAllowed(subscription.Endpoint, out var endpoint) || endpoint is null)
        {
            return PushOutcome.Failed;
        }

        var now = time.GetUtcNow();
        if (lastSent.TryGetValue(subscription.Id, out var before) && now - before < options.MinInterval)
        {
            return PushOutcome.Skipped;
        }

        lastSent[subscription.Id] = now;
        if (lastSent.Count > 10_000)
        {
            foreach (var old in lastSent.Where(p => now - p.Value > options.MinInterval).Select(p => p.Key).ToList())
            {
                _ = lastSent.TryRemove(old, out _);
            }
        }

        byte[] body;
        try
        {
            body = WebPushCrypto.Encrypt(Encoding.UTF8.GetBytes("""{"t":"mail"}"""), WebPushCrypto.FromBase64Url(subscription.P256dh) ?? [], WebPushCrypto.FromBase64Url(subscription.Auth) ?? []);
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return PushOutcome.Failed; // the keys of the browser are not usable
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.RequestTimeout);
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Push, "send");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("Authorization", WebPushCrypto.VapidAuthorization(endpoint, options.Subject!, keys.Value.Private, keys.Value.Public, now));
            request.Headers.TryAddWithoutValidation("TTL", ((int)options.Ttl.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation("Urgency", "normal");
            request.Headers.TryAddWithoutValidation("Topic", "new-mail"); // a newer message replaces one that was not delivered yet
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            call.Finish(response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone ? ExternalCalls.Outcomes.Ok : ExternalCalls.Outcomes.Refused);
            return response.StatusCode switch
            {
                HttpStatusCode.NotFound or HttpStatusCode.Gone => PushOutcome.Gone,
                _ when response.IsSuccessStatusCode => PushOutcome.Sent,
                _ => PushOutcome.Failed,
            };
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                call.Finish(ExternalCalls.Outcomes.Cancelled);
                throw;
            }

            if (exception is OperationCanceledException)
            {
                call.Finish(ExternalCalls.Outcomes.Timeout);
            }

            return PushOutcome.Failed;
        }
    }

    public void Dispose() => client.Dispose();

    private static HttpClient CreateClient(PushOptions options, IDnsResolver dns, Func<IPAddress, bool> allowed)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.RequestTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, token) => GuardedConnect.ConnectAsync(dns, allowed, context, token),
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 16 * 1024 };
    }
}
