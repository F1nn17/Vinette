using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Oidc;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Push;

/// <summary>
/// Follows the mailboxes that have a push subscription, for as long as a web session of the mailbox lives (VIN-250, ADR-0031): one listener per mailbox on the shared watching
/// connection (<see cref="IMailboxWatcher"/>), so a mailbox costs the mail server nothing more than the connection that the open app keeps anyway. When a message arrives
/// in a folder the user chose (the inbox unless chosen otherwise, VIN-337), every subscribed device gets the wake-up. The password is not kept here: it is revealed from the session whenever the watching connection has to be
/// opened, and when the session has ended (sign-out, expiry) the listener is dropped, so push stops until the user signs in again.
/// </summary>
public sealed partial class PushWatchService(
    IMailboxWatcher watcher,
    SessionService sessions,
    IPushSubscriptionStore store,
    IPushSender sender,
    Vinette.Core.Settings.IUserSettingsStore settings,
    IOptions<PushOptions> options,
    ILogger<PushWatchService> logger,
    RejectedSessions rejected,
    OidcSessionRefresher? refresher = null) : BackgroundService
{
    private readonly ConcurrentDictionary<string, Entry> watched = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>The mailboxes followed now.</summary>
    public int Count => watched.Count;

    /// <summary>
    /// Makes sure the mailbox of the session is followed if it has devices subscribed (called when the app connects, and when a device subscribes). Does nothing when push is off,
    /// the mailbox is already followed by a living session, or the limit of followed mailboxes is reached.
    /// </summary>
    public async Task EnsureAsync(string address, string sessionId, CancellationToken cancellationToken)
    {
        if (!sender.Enabled)
        {
            return;
        }

        var key = MailboxKey.Of(address);
        if (watched.TryGetValue(key, out var existing) && await sessions.PeekAsync(existing.SessionId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return;
        }

        if ((await store.GetAsync(address, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            Forget(key);
            return;
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (watched.TryGetValue(key, out existing))
            {
                if (await sessions.PeekAsync(existing.SessionId, cancellationToken).ConfigureAwait(false) is not null)
                {
                    return;
                }

                Forget(key);
            }

            if (watched.Count >= options.Value.MaxWatchedMailboxes)
            {
                LimitReached(logger, options.Value.MaxWatchedMailboxes);
                return;
            }

            var subscription = watcher.Subscribe(
                address,
                sessionId,
                token => CredentialsAsync(sessionId, token),
                change => OnChangeAsync(address, change),
                async (refused, token) => _ = await rejected.EndIfStillKeptAsync(sessionId, refused, token).ConfigureAwait(false));
            watched[key] = new Entry(subscription, sessionId);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    /// <summary>Stops following the mailbox (its last device unsubscribed).</summary>
    public void Forget(string mailboxKey)
    {
        if (watched.TryRemove(mailboxKey, out var entry))
        {
            entry.Subscription.Dispose();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                foreach (var (key, entry) in watched.ToArray())
                {
                    if (await sessions.PeekAsync(entry.SessionId, stoppingToken).ConfigureAwait(false) is null)
                    {
                        Forget(key); // the session ended: push stops until the user signs in again
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CheckFailed(logger, exception);
        }
        finally
        {
            foreach (var key in watched.Keys.ToArray())
            {
                Forget(key);
            }
        }
    }

    private async ValueTask<MailCredentials?> CredentialsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = await sessions.PeekAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is not null && refresher is not null)
        {
            try
            {
                session = await refresher.EnsureFreshAsync(session, cancellationToken).ConfigureAwait(false);
            }
            catch (IdentityProviderUnavailableException)
            {
                // try the token we have; if it has run out the mail server says so and the listener is let go
            }
        }

        return session is null ? null : sessions.ToMailCredentials(session);
    }

    private async ValueTask OnChangeAsync(string address, MailboxEvent change)
    {
        if (change is not MessageArrived)
        {
            return;
        }

        try
        {
            if (!(await settings.GetAsync(address, CancellationToken.None).ConfigureAwait(false)).Announces(change.Folder))
            {
                return; // a folder the user did not choose (VIN-337)
            }

            var devices = await store.GetAsync(address, CancellationToken.None).ConfigureAwait(false);
            var gone = new List<string>();
            foreach (var device in devices)
            {
                using var limit = new CancellationTokenSource(options.Value.RequestTimeout + TimeSpan.FromSeconds(5));
                if (await sender.SendNewMailAsync(device, limit.Token).ConfigureAwait(false) == PushOutcome.Gone)
                {
                    gone.Add(device.Id);
                }
            }

            if (gone.Count > 0)
            {
                var left = await store.UpdateAsync(address, current => [.. current.Where(d => !gone.Contains(d.Id))], CancellationToken.None).ConfigureAwait(false);
                if (left.Count == 0)
                {
                    Forget(MailboxKey.Of(address));
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            PushFailed(logger, exception.GetType().Name);
        }
    }

    public override void Dispose()
    {
        gate.Dispose();
        base.Dispose();
    }

    private sealed record Entry(IDisposable Subscription, string SessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Push is not started for another mailbox: {Max} mailboxes are followed already (Push:MaxWatchedMailboxes)")]
    private static partial void LimitReached(ILogger logger, int max);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking the sessions of the mailboxes followed for push failed.")]
    private static partial void CheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sending push messages failed ({Reason})")]
    private static partial void PushFailed(ILogger logger, string reason);
}
