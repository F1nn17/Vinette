using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

/// <summary>Which web addresses a webhook may name (VIN-234): https, no user name, a host that is not an address of this machine or its network, an allowed port.</summary>
public static class WebhookAddress
{
    /// <summary>The address as a <see cref="Uri"/> when it may be used; null otherwise. The check is made again, on the address the name resolves to, at every call (<see cref="GuardedWebhookSender"/>).</summary>
    public static Uri? Validate(string? text, IReadOnlyCollection<int> allowedPorts)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000 || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !allowedPorts.Contains(uri.Port) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        var host = uri.IdnHost;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || !host.Contains('.', StringComparison.Ordinal) && !IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return null;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var literal) && !AddressPolicy.IsPublic(literal) ? null : uri;
    }
}

/// <summary>Makes the call of a webhook. Replaceable in tests.</summary>
public interface IWebhookSender
{
    /// <summary>Posts <paramref name="body"/> to <paramref name="address"/> and says whether the receiver answered with success (2xx). Never follows a redirect, never sends or keeps cookies.</summary>
    Task<bool> SendAsync(Uri address, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

/// <summary>The default sender: the name is resolved once and only a public address is connected to (the rule of every call the server makes for a user's content), https only, no redirects.</summary>
public sealed class GuardedWebhookSender : IWebhookSender, IDisposable
{
    private readonly WebhooksOptions options;
    private readonly HttpClient client;

    public GuardedWebhookSender(IOptions<WebhooksOptions> options, IDnsResolver dns, IOptions<ExternalImagesOptions> images)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(images);
        this.options = options.Value;
        Func<IPAddress, bool> allowed = images.Value.AllowPrivateAddresses ? _ => true : AddressPolicy.IsPublic;
        client = new HttpClient(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ConnectTimeout = this.options.Timeout,
                PooledConnectionLifetime = TimeSpan.FromSeconds(30),
                ConnectCallback = (context, token) => GuardedConnect.ConnectAsync(dns, allowed, context, token),
            },
            disposeHandler: true)
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<bool> SendAsync(Uri address, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json")) };
            request.Headers.UserAgent.ParseAdd("Vinette-Webhook/1");
            request.Headers.Referrer = null;
            foreach (var (name, value) in headers)
            {
                _ = request.Headers.TryAddWithoutValidation(name, value);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return false;
        }
    }

    public void Dispose() => client.Dispose();
}

/// <summary>What the call of a webhook says, and how it is signed (VIN-234). Never the text of a mail.</summary>
public static class WebhookPayload
{
    public const string SignatureHeader = "X-Vinette-Signature";
    public const string EventHeader = "X-Vinette-Event";
    public const string DeliveryHeader = "X-Vinette-Delivery";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The body: the event, the mailbox, the folder, the message id, when it arrived; the sender and the subject only if the user asked for them.</summary>
    public static string Body(string deliveryId, string mailbox, MessageListItem item, bool includeSender, bool includeSubject) =>
        JsonSerializer.Serialize(
            new
            {
                @event = "message.new",
                delivery = deliveryId,
                mailbox,
                folder = item.Id.Folder,
                messageId = item.Id.ToString(),
                date = item.Date,
                from = includeSender ? item.From?.Address : null,
                subject = includeSubject ? item.Subject : null,
            },
            Json);

    /// <summary>The signature header: <c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body" with the secret&gt;</c>. A receiver checks it and the age of <c>t</c>.</summary>
    public static string Sign(string secret, string body, DateTimeOffset now)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body));
        return "t=" + timestamp + ",v1=" + Convert.ToHexStringLower(mac);
    }
}

/// <summary>
/// One round of the webhooks (VIN-234): for every token that has a live webhook, looks at its inbox, and announces the messages that arrived since the last round. The state (the last
/// message seen) is kept in memory: after a restart the round starts from what is in the inbox then, so mail that arrived while the server was down is not announced. A message whose
/// announcement fails after the allowed attempts is given up, and after <see cref="WebhooksOptions.DisableAfterFailures"/> such messages in a row the webhook is switched off.
/// </summary>
public sealed partial class WebhookRunner(
    IAppTokenStore store,
    AppTokenService tokens,
    IMailGateway gateway,
    ICredentialProtector protector,
    IWebhookSender sender,
    IOptions<WebhooksOptions> options,
    IOptions<AppTokensOptions> tokenOptions,
    IAuditLog audit,
    TimeProvider time,
    ILogger<WebhookRunner> logger)
{
    private readonly Dictionary<string, (uint Validity, uint Uid)> seen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> failures = new(StringComparer.Ordinal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A webhook round failed ({Reason})")]
    private partial void RoundFailed(string reason);

    /// <summary>Forgets what is known of a token (its webhook was changed or removed).</summary>
    public void Forget(string connectionId)
    {
        lock (seen)
        {
            _ = seen.Remove(connectionId);
            _ = failures.Remove(connectionId);
        }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !tokenOptions.Value.Enabled)
        {
            return;
        }

        foreach (var token in await store.ListWithWebhooksAsync(cancellationToken).ConfigureAwait(false))
        {
            if (token.Webhook is not { DisabledAt: null } || token.ExpiresAt <= time.GetUtcNow())
            {
                continue;
            }

            try
            {
                await PollAsync(token, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The mailbox could not be read now (server down, password changed): tried again in the next round. Nothing about the mailbox goes into the log.
                RoundFailed(exception.GetType().Name);
            }
        }
    }

    private async Task PollAsync(AppTokenRecord token, CancellationToken cancellationToken)
    {
        var webhook = token.Webhook!;
        var connection = tokens.ConnectionIdOf(token);
        var credentials = tokens.ToMailCredentials(token);
        var page = await gateway.ExecuteAsync(
            credentials,
            (session, ct) => session.ListMessagesAsync(new MessageListQuery("INBOX", null, MessageListQuery.MaxLimit, NewestFirst: true, IncludePreview: false), ct),
            cancellationToken).ConfigureAwait(false);
        var newest = page.Items.Count == 0 ? 0 : page.Items.Max(i => i.Id.Uid);
        (uint Validity, uint Uid) last;
        lock (seen)
        {
            if (!seen.TryGetValue(connection, out last) || last.Validity != page.UidValidity)
            {
                // The first look (or the numbering of the folder changed): what is there now is the starting point, not news.
                seen[connection] = (page.UidValidity, newest);
                return;
            }
        }

        var fresh = page.Items.Where(i => i.Id.Uid > last.Uid).OrderBy(i => i.Id.Uid).Take(options.Value.MaxPerRound).ToList();
        if (fresh.Count == 0)
        {
            return;
        }

        var address = WebhookAddress.Validate(webhook.Url, options.Value.AllowedPorts);
        var secret = protector.Unprotect(webhook.ProtectedSecret);
        foreach (var item in fresh)
        {
            var delivered = address is not null && await DeliverAsync(token, webhook, address, secret, item, cancellationToken).ConfigureAwait(false);
            lock (seen)
            {
                seen[connection] = (page.UidValidity, item.Id.Uid);
            }

            var count = 0;
            lock (seen)
            {
                failures[connection] = count = delivered ? 0 : failures.GetValueOrDefault(connection) + 1;
            }

            if (!delivered && count >= options.Value.DisableAfterFailures)
            {
                _ = await store.UpdateAsync(token.Address, token.Id, t => t.Webhook is null ? t : t with { Webhook = t.Webhook with { DisabledAt = time.GetUtcNow() } }, cancellationToken).ConfigureAwait(false);
                audit.Record(new AuditEvent("webhook.disabled", "succeeded", token.Address, null, new Dictionary<string, string> { ["token"] = token.Id }));
                Forget(connection);
                return;
            }
        }
    }

    private async Task<bool> DeliverAsync(AppTokenRecord token, AppTokenWebhook webhook, Uri address, string secret, MessageListItem item, CancellationToken cancellationToken)
    {
        var delivery = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var body = WebhookPayload.Body(delivery, token.Address, item, webhook.IncludeSender, webhook.IncludeSubject);
        var pause = TimeSpan.FromSeconds(1);
        for (var attempt = 1; attempt <= options.Value.MaxAttempts; attempt++)
        {
            var headers = new Dictionary<string, string>
            {
                [WebhookPayload.SignatureHeader] = WebhookPayload.Sign(secret, body, time.GetUtcNow()),
                [WebhookPayload.EventHeader] = "message.new",
                [WebhookPayload.DeliveryHeader] = delivery,
            };
            if (await sender.SendAsync(address, body, headers, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (attempt < options.Value.MaxAttempts)
            {
                await Task.Delay(pause, time, cancellationToken).ConfigureAwait(false);
                pause *= 2;
            }
        }

        return false;
    }
}

/// <summary>Runs the webhook rounds on a timer.</summary>
public sealed class WebhookService(WebhookRunner runner, IOptions<WebhooksOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Value.PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await runner.RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
