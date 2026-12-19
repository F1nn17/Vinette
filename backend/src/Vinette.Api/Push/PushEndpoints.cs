using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Push;

/// <summary>What the browser needs to subscribe, and the devices already subscribed.</summary>
/// <param name="Enabled">Web Push is switched on (<c>Push:Enabled</c>).</param>
/// <param name="PublicKey">The public VAPID key, for <c>PushManager.subscribe</c>; absent when it is off.</param>
/// <param name="Devices">The devices of this mailbox that are subscribed (no endpoints or keys).</param>
public sealed record PushStateResponse(bool Enabled, string? PublicKey, IReadOnlyList<PushDeviceDto> Devices);

/// <summary>A subscribed device as the user sees it.</summary>
public sealed record PushDeviceDto(string Id, string Label, DateTimeOffset Created);

/// <summary>What the browser gives after <c>PushManager.subscribe</c> (<c>PushSubscription.toJSON()</c>).</summary>
/// <param name="Endpoint">The address of the browser's push service for this device.</param>
/// <param name="P256dh">The device's public key (base64url).</param>
/// <param name="Auth">The device's authentication secret (base64url).</param>
/// <param name="Label">A short name to tell devices apart (what the browser is).</param>
public sealed record PushSubscribeBody(string? Endpoint, string? P256dh, string? Auth, string? Label);

/// <summary>
/// Web Push (VIN-250, ADR-0031): <c>GET /push</c> (is it on, the public key, the devices), <c>POST /push/subscriptions</c>, <c>DELETE /push/subscriptions/{id}</c>. Push is about the
/// mailbox of the sign-in, not about mailboxes connected next to it; it works only while a session of the mailbox lives. Without <c>Push:Enabled</c> everything but the
/// state answers 404 <c>push_disabled</c>.
/// </summary>
public static class PushEndpoints
{
    public static IEndpointRouteBuilder MapPush(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/push").WithTags("Push");
        group.MapGet("/", StateAsync).WithName("GetPushState").Produces<PushStateResponse>();
        group.MapPost("/subscriptions", SubscribeAsync).WithName("SubscribePush").Produces<PushDeviceDto>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapDelete("/subscriptions/{id}", UnsubscribeAsync).WithName("UnsubscribePush").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    private static string Mailbox(HttpContext http) => (http.GetSession() ?? throw new InvalidOperationException("The request has no session; the endpoint must require authentication.")).Address;

    private static PushDeviceDto ToDto(PushSubscriptionEntry entry) => new(entry.Id, entry.Label, entry.Created);

    private static async Task<IResult> StateAsync(HttpContext http, IPushSender sender, IPushSubscriptionStore store, IOptions<PushOptions> options, CancellationToken cancellationToken)
    {
        if (!sender.Enabled)
        {
            return Results.Ok(new PushStateResponse(false, null, []));
        }

        var devices = await store.GetAsync(Mailbox(http), cancellationToken);
        return Results.Ok(new PushStateResponse(true, options.Value.VapidPublicKey, [.. devices.Select(ToDto)]));
    }

    private static async Task<IResult> SubscribeAsync(
        PushSubscribeBody body,
        HttpContext http,
        IPushSender sender,
        IPushSubscriptionStore store,
        PushWatchService watch,
        IOptions<PushOptions> options,
        IAuditLog audit,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!sender.Enabled)
        {
            return Problem(StatusCodes.Status404NotFound, "Notifications on this device are not available here.", ErrorCodes.PushDisabled);
        }

        var session = http.GetSession()!;
        var p256dh = WebPushCrypto.FromBase64Url(body.P256dh);
        var auth = WebPushCrypto.FromBase64Url(body.Auth);
        if (!PushEndpointPolicy.IsAllowed(body.Endpoint, out _) || !WebPushCrypto.IsValidPublicKey(p256dh) || auth is not { Length: 16 })
        {
            return Problem(StatusCodes.Status400BadRequest, "This device cannot be subscribed.", ErrorCodes.PushSubscriptionInvalid);
        }

        var label = new string([.. (body.Label ?? string.Empty).Where(c => !char.IsControl(c))]).Trim();
        label = label.Length > 60 ? label[..60] : label;
        var entry = new PushSubscriptionEntry(Guid.NewGuid().ToString("N"), body.Endpoint!, body.P256dh!, body.Auth!, label, time.GetUtcNow());
        var max = options.Value.MaxSubscriptionsPerMailbox;
        var tooMany = false;
        _ = await store.UpdateAsync(
            session.Address,
            current =>
            {
                // The same device again (the same endpoint) replaces its old entry.
                var others = current.Where(d => !string.Equals(d.Endpoint, entry.Endpoint, StringComparison.Ordinal)).ToList();
                if (others.Count >= max)
                {
                    tooMany = true;
                    return current;
                }

                return [.. others, entry];
            },
            cancellationToken);
        if (tooMany)
        {
            return Problem(StatusCodes.Status409Conflict, "Too many devices are subscribed. Remove one first.", ErrorCodes.TooManyPushDevices);
        }

        audit.Record(new AuditEvent("push.subscribe", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString()));
        await watch.EnsureAsync(session.Address, session.Id, cancellationToken);
        return Results.Created($"/api/v1/push/subscriptions/{entry.Id}", ToDto(entry));
    }

    private static async Task<IResult> UnsubscribeAsync(string id, HttpContext http, IPushSubscriptionStore store, PushWatchService watch, IAuditLog audit, CancellationToken cancellationToken)
    {
        var session = http.GetSession()!;
        var found = false;
        var left = await store.UpdateAsync(
            session.Address,
            current =>
            {
                found = current.Any(d => string.Equals(d.Id, id, StringComparison.Ordinal));
                return found ? [.. current.Where(d => !string.Equals(d.Id, id, StringComparison.Ordinal))] : current;
            },
            cancellationToken);
        if (!found)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such device.", ErrorCodes.NotFound);
        }

        if (left.Count == 0)
        {
            watch.Forget(MailboxKey.Of(session.Address));
        }

        audit.Record(new AuditEvent("push.unsubscribe", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString()));
        return Results.NoContent();
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
