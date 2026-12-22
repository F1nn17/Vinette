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
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Telemetry;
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
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Webhook, "deliver");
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
            call.Finish(response.IsSuccessStatusCode ? ExternalCalls.Outcomes.Ok : ExternalCalls.Outcomes.Refused);
            return response.IsSuccessStatusCode;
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
    public const string AttemptHeader = "X-Vinette-Attempt";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The body: the event, the mailbox, the folder, the message id, when it arrived; the sender and the subject only if the user asked for them.</summary>
    public static string Body(string deliveryId, string mailbox, MessageId id, DateTimeOffset date, string? from, string? subject) =>
        JsonSerializer.Serialize(
            new
            {
                @event = "message.new",
                delivery = deliveryId,
                mailbox,
                folder = id.Folder,
                messageId = id.ToString(),
                date,
                from,
                subject,
            },
            Json);

    /// <summary>
    /// The identifier of the announcement of one message: the same for every try, on every instance, so a receiver that gets a call twice (a try whose answer was lost, an instance that died
    /// after calling) can tell. It names the webhook generation, the folder numbering and the message, and nothing else.
    /// </summary>
    public static string DeliveryId(string connectionId, long stamp, uint uidValidity, uint uid) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{connectionId}|{stamp}|{uidValidity}|{uid}"))))[..16];

    /// <summary>The signature header: <c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body" with the secret&gt;</c>. A receiver checks it and the age of <c>t</c>.</summary>
    public static string Sign(string secret, string body, DateTimeOffset now)
    {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body));
        return "t=" + timestamp + ",v1=" + Convert.ToHexStringLower(mac);
    }
}

/// <summary>
/// One round of the webhooks (VIN-234, VIN-255, VIN-286): for every token that has a live webhook, (1) looks at its inbox and queues an announcement for every message that arrived since the
/// last round, however many there are (the inbox is read in pages after the position, not just the newest ones), then (2) delivers the announcements that are due. The position and the queue
/// are kept in <see cref="INotificationCursors"/>: in Redis they are shared by every instance, so a message is queued by one of them and called for by one of them, and they outlive a restart,
/// so mail that arrived while the server was down is announced afterwards (without Redis they are in memory and a restart starts from what is in the inbox then). Queueing a message and moving
/// the position past it is one step, and a message stays in the queue until its call is answered or given up, so a crash between the two loses nothing: at worst the call is made again, with the same
/// delivery identifier. A call that fails is made again later with a pause that doubles (<see cref="WebhooksOptions.RetryBackoff"/>); one that fails <see cref="WebhooksOptions.MaxAttempts"/> times is given up,
/// and after <see cref="WebhooksOptions.DisableAfterFailures"/> such messages in a row the webhook is switched off. The queue holds at most <see cref="WebhooksOptions.MaxQueued"/> announcements: when
/// it is full the mailbox is simply not read further, and the rest is queued when there is room. Everything belongs to the generation of the webhook (when it was set): a late round of a webhook that was
/// replaced, switched off or removed finds nothing of its own to change.
/// </summary>
public sealed partial class WebhookRunner(
    IAppTokenStore store,
    AppTokenService tokens,
    IMailGateway gateway,
    ICredentialProtector protector,
    IWebhookSender sender,
    INotificationCursors cursors,
    IOptions<WebhooksOptions> options,
    IOptions<AppTokensOptions> tokenOptions,
    IAuditLog audit,
    TimeProvider time,
    ILogger<WebhookRunner> logger)
{
    /// <summary>How many webhooks are looked at and called at the same time in one round.</summary>
    internal const int MaxParallelPolls = 8;

    private const string Folder = "INBOX";

    [LoggerMessage(Level = LogLevel.Warning, Message = "A webhook round failed ({Reason})")]
    private partial void RoundFailed(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook announcements that waited too long were dropped ({Count})")]
    private partial void AnnouncementsExpired(int count);

    /// <summary>Forgets what is known of a token (its webhook was changed or removed): the position and the queue. If the shared state cannot be reached they are left to expire: a changed webhook never uses them (they belong to the webhook they were made for).</summary>
    public async Task ForgetAsync(string connectionId, CancellationToken cancellationToken)
    {
        try
        {
            await cursors.ForgetAsync(connectionId, cancellationToken).ConfigureAwait(false);
        }
        catch (SharedStateUnavailableException)
        {
            RoundFailed("SharedStateUnavailable");
        }
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || !tokenOptions.Value.Enabled)
        {
            return;
        }

        // One endpoint that does not answer costs a message MaxAttempts x Timeout and a webhook DisableAfterFailures messages, minutes in all: the others must not wait for it.
        var due = (await store.ListWithWebhooksAsync(cancellationToken).ConfigureAwait(false))
            .Where(token => token.Webhook is { DisabledAt: null } && token.ExpiresAt > time.GetUtcNow())
            .ToList();
        Vinette.Api.Endpoints.AppMetrics.WebhookRoundBegin();
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelPolls, CancellationToken = cancellationToken }, async (token, ct) =>
        {
            try
            {
                await PollAsync(token, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The mailbox or the shared state could not be read now (server down, password changed): tried again in the next round. Nothing about the mailbox goes into the log
                RoundFailed(exception.GetType().Name);
            }
        }).ConfigureAwait(false);
        Vinette.Api.Endpoints.AppMetrics.WebhookRoundEnd();
    }

    private async Task PollAsync(AppTokenRecord token, CancellationToken cancellationToken)
    {
        try
        {
            await QueueNewMessagesAsync(token, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The mailbox cannot be read now: what is already queued is still delivered below (unless it needs the mailbox too).
            RoundFailed(exception.GetType().Name);
        }

        await DeliverDueAsync(token, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues an announcement for every message after the position, oldest first, a page at a time; moves the position with them.</summary>
    private async Task QueueNewMessagesAsync(AppTokenRecord token, CancellationToken cancellationToken)
    {
        var webhook = token.Webhook!;
        var connection = tokens.ConnectionIdOf(token);
        var credentials = tokens.ToMailCredentials(token);
        var newestPage = await gateway.ExecuteAsync(
            credentials,
            (session, ct) => session.ListMessagesAsync(new MessageListQuery(Folder, null, 1, NewestFirst: true, IncludePreview: false), ct),
            cancellationToken).ConfigureAwait(false);
        var newest = newestPage.Items.Count == 0 ? 0 : newestPage.Items.Max(i => i.Id.Uid);
        var stamp = webhook.CreatedAt.UtcTicks;
        if (await cursors.GetAsync(connection, cancellationToken).ConfigureAwait(false) is not { } position || position.Stamp != stamp || position.Validity != newestPage.UidValidity)
        {
            // The first look (or the webhook was set again, or the numbering of the folder changed): what is there now is the starting point, not news.
            await cursors.StartAsync(connection, new NotificationCursor(stamp, newestPage.UidValidity, newest), cancellationToken).ConfigureAwait(false);
            return;
        }

        // The page that is read ends where the queue would be full: a full queue (a receiver that is down) stops the reading, it does not lose messages.
        while (newest > position.Uid)
        {
            var after = position.Uid == 0 ? (MessageCursor?)null : new MessageCursor(position.Validity, position.Uid);
            var page = await gateway.ExecuteAsync(
                credentials,
                (session, ct) => session.ListMessagesAsync(new MessageListQuery(Folder, after, MessageListQuery.MaxLimit, NewestFirst: false, IncludePreview: false), ct),
                cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            var announcements = page.Items
                .Where(i => i.Id.Uid > position.Uid)
                .OrderBy(i => i.Id.Uid)
                .Select(i => new QueuedNotification(i.Id.Uid, 0, i.Date.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds()))
                .ToList();
            if (announcements.Count == 0 || page.UidValidity != position.Validity)
            {
                return;
            }

            // Claim the messages before announcing them: of two instances that see them, only the one that moves the position queues them.
            var queued = await cursors.EnqueueAsync(connection, position, announcements, options.Value.MaxQueued, now, cancellationToken).ConfigureAwait(false);
            if (queued <= 0)
            {
                return;
            }

            position = position with { Uid = announcements[queued - 1].Uid };
            if (queued < announcements.Count || page.Next is null)
            {
                return;
            }
        }
    }

    /// <summary>Calls the webhook for the announcements that are due (at most <see cref="WebhooksOptions.MaxPerRound"/>), oldest first.</summary>
    private async Task DeliverDueAsync(AppTokenRecord token, CancellationToken cancellationToken)
    {
        var webhook = token.Webhook!;
        var connection = tokens.ConnectionIdOf(token);
        var stamp = webhook.CreatedAt.UtcTicks;
        var settings = options.Value;
        var started = time.GetUtcNow();
        var lease = settings.PollInterval * 2 + settings.Timeout;
        if (await cursors.ClaimAsync(connection, stamp, started, lease, settings.MaxEventAge, settings.MaxPerRound, cancellationToken).ConfigureAwait(false) is not { } claim)
        {
            return;
        }

        if (claim.Expired > 0)
        {
            AnnouncementsExpired(claim.Expired);
            Vinette.Api.Endpoints.AppMetrics.WebhookAnnouncement("expired", claim.Expired);
        }

        if (claim.Events.Count > 0)
        {
            // What this round took in: how many are due and how long the oldest has waited since it arrived (numbers only, for the queue gauges).
            Vinette.Api.Endpoints.AppMetrics.WebhookSeen(claim.Events.Count, TimeSpan.FromMilliseconds(Math.Max(0, started.ToUnixTimeMilliseconds() - claim.Events.Min(e => e.EnqueuedMs))));
        }

        if (claim.Events.Count == 0 || await cursors.GetAsync(connection, cancellationToken).ConfigureAwait(false) is not { } position || position.Stamp != stamp)
        {
            return;
        }

        var address = WebhookAddress.Validate(webhook.Url, settings.AllowedPorts);
        var secret = protector.Unprotect(webhook.ProtectedSecret);
        var needsMessage = webhook.IncludeSender || webhook.IncludeSubject;
        var messages = needsMessage ? await ReadMessagesAsync(tokens.ToMailCredentials(token), position.Validity, claim.Events, cancellationToken).ConfigureAwait(false) : [];
        foreach (var announcement in claim.Events)
        {
            // What is claimed is ours until the lease runs out; past that another instance may take it, so do not start a call that could end after it.
            if (time.GetUtcNow() + settings.Timeout >= started + lease)
            {
                return;
            }

            // The webhook may have been replaced or switched off while the earlier calls were made: its successor starts afresh.
            if (await cursors.GetAsync(connection, cancellationToken).ConfigureAwait(false) is not { } current || current.Stamp != stamp)
            {
                return;
            }

            MessageListItem? message = null;
            if (needsMessage && !messages.TryGetValue(announcement.Uid, out message))
            {
                // Deleted before it was announced: there is nothing to say about it.
                _ = await cursors.CompleteAsync(connection, stamp, announcement, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var delivered = address is not null && await DeliverAsync(token, webhook, address, secret, position.Validity, announcement, message, cancellationToken).ConfigureAwait(false);
            if (delivered)
            {
                Vinette.Api.Endpoints.AppMetrics.WebhookAnnouncement("delivered");
                _ = await cursors.CompleteAsync(connection, stamp, announcement, cancellationToken).ConfigureAwait(false);
            }
            else if (address is not null && announcement.Attempt + 1 < settings.MaxAttempts)
            {
                Vinette.Api.Endpoints.AppMetrics.WebhookAnnouncement("retried");
                _ = await cursors.RetryAsync(connection, stamp, announcement, time.GetUtcNow() + PauseAfter(announcement.Attempt + 1), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Vinette.Api.Endpoints.AppMetrics.WebhookAnnouncement("failed");
                if (await cursors.GiveUpAsync(connection, stamp, announcement, cancellationToken).ConfigureAwait(false) >= settings.DisableAfterFailures)
                {
                    _ = await store.UpdateAsync(token.Address, token.Id, t => SwitchOff(t, webhook.CreatedAt, time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
                    audit.Record(new AuditEvent("webhook.disabled", "succeeded", token.Address, null, new Dictionary<string, string> { ["token"] = token.Id }));
                    await ForgetAsync(connection, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
        }
    }

    /// <summary>The pause before the next try of a message whose <paramref name="failedAttempts"/>-th try has just failed: <see cref="WebhooksOptions.RetryBackoff"/>, doubling, up to <see cref="WebhooksOptions.MaxRetryBackoff"/>.</summary>
    internal TimeSpan PauseAfter(int failedAttempts)
    {
        var settings = options.Value;
        var pause = settings.RetryBackoff;
        for (var i = 1; i < failedAttempts && pause < settings.MaxRetryBackoff; i++)
        {
            pause *= 2;
        }

        return pause < settings.MaxRetryBackoff ? pause : settings.MaxRetryBackoff;
    }

    /// <summary>The messages of the announcements, for a webhook that tells the sender or the subject: found by reading the inbox from the oldest of them. A message that is gone is simply missing.</summary>
    private async Task<Dictionary<uint, MessageListItem>> ReadMessagesAsync(MailCredentials credentials, uint validity, IReadOnlyList<QueuedNotification> announcements, CancellationToken cancellationToken)
    {
        var wanted = announcements.Select(a => a.Uid).ToHashSet();
        var lowest = wanted.Min();
        var highest = wanted.Max();
        var found = new Dictionary<uint, MessageListItem>();
        var after = lowest <= 1 ? (MessageCursor?)null : new MessageCursor(validity, lowest - 1);
        for (var pages = 0; pages < 10 && found.Count < wanted.Count; pages++)
        {
            var start = after;
            var page = await gateway.ExecuteAsync(
                credentials,
                (session, ct) => session.ListMessagesAsync(new MessageListQuery(Folder, start, MessageListQuery.MaxLimit, NewestFirst: false, IncludePreview: false), ct),
                cancellationToken).ConfigureAwait(false);
            foreach (var item in page.Items.Where(i => wanted.Contains(i.Id.Uid)))
            {
                found[item.Id.Uid] = item;
            }

            if (page.Next is null || page.Items.Count == 0 || page.Items[^1].Id.Uid >= highest)
            {
                break;
            }

            after = page.Next;
        }

        return found;
    }

    /// <summary>
    /// Switches off the webhook that failed, and only that one: the user may have set a new one (a new <c>CreatedAt</c>) while the old one was failing, and a late switch-off must not turn it off (N-01, VIN-276).
    /// </summary>
    internal static AppTokenRecord SwitchOff(AppTokenRecord token, DateTimeOffset failedWebhookCreatedAt, DateTimeOffset now) =>
        token.Webhook is { } current && current.CreatedAt == failedWebhookCreatedAt ? token with { Webhook = current with { DisabledAt = now } } : token;

    /// <summary>One try: the same body and delivery identifier every time (the signature and its time are made anew), the number of the try in a header.</summary>
    private async Task<bool> DeliverAsync(AppTokenRecord token, AppTokenWebhook webhook, Uri address, string secret, uint validity, QueuedNotification announcement, MessageListItem? message, CancellationToken cancellationToken)
    {
        var delivery = WebhookPayload.DeliveryId(tokens.ConnectionIdOf(token), webhook.CreatedAt.UtcTicks, validity, announcement.Uid);
        var body = WebhookPayload.Body(
            delivery,
            token.Address,
            new MessageId(Folder, validity, announcement.Uid),
            DateTimeOffset.FromUnixTimeMilliseconds(announcement.ArrivedMs),
            webhook.IncludeSender ? message?.From?.Address : null,
            webhook.IncludeSubject ? message?.Subject : null);
        var headers = new Dictionary<string, string>
        {
            [WebhookPayload.SignatureHeader] = WebhookPayload.Sign(secret, body, time.GetUtcNow()),
            [WebhookPayload.EventHeader] = "message.new",
            [WebhookPayload.DeliveryHeader] = delivery,
            [WebhookPayload.AttemptHeader] = (announcement.Attempt + 1).ToString(CultureInfo.InvariantCulture),
        };
        return await sender.SendAsync(address, body, headers, cancellationToken).ConfigureAwait(false);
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
