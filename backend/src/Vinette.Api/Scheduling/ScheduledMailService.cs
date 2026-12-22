using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Api.Mail;
using Vinette.Api.Oidc;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Scheduling;
using Vinette.Core.Sessions;

namespace Vinette.Api.Scheduling;

/// <summary>Why a message could not be scheduled.</summary>
public enum ScheduleRefusal
{
    /// <summary>The time is sooner than <c>Scheduling:MinDelay</c> from now (or past).</summary>
    TooSoon,

    /// <summary>The time is later than <c>Scheduling:MaxDelay</c> from now.</summary>
    TooLate,

    /// <summary>The mailbox already has <c>Scheduling:MaxPerMailbox</c> scheduled messages.</summary>
    TooMany,
}

/// <summary>A message was not put in the queue (see <see cref="Reason"/>).</summary>
public sealed class ScheduleRefusedException(ScheduleRefusal reason, string message) : Exception(message)
{
    public ScheduleRefusal Reason { get; } = reason;
}

/// <summary>What became of cancelling a scheduled message.</summary>
public enum CancelOutcome
{
    /// <summary>The message is back among the drafts (or, for a note of a failure, the note is gone).</summary>
    Cancelled,

    /// <summary>There is no such scheduled message.</summary>
    NotFound,

    /// <summary>The mailbox has no drafts folder to put the message in, so it stays scheduled.</summary>
    NoDraftsFolder,

    /// <summary>The message is being handed to the mail server this moment: putting it among the drafts too could send it twice.</summary>
    BeingSent,
}

/// <summary>
/// The messages that are sent later (VIN-107, ADR-0008): putting one in the queue, listing, cancelling (the message goes back among the drafts), and
/// sending those whose time has come. The mailbox password is kept, encrypted with a limited life, only for a message that waits, and is gone with it;
/// a message is never lost: what cannot be sent goes to the drafts folder.
/// </summary>
public sealed partial class ScheduledMailService(
    IScheduledMailStore store,
    IMessageComposer composer,
    IOutgoingMail outgoing,
    IMailGateway gateway,
    IRecipientSuggestions suggestions,
    IDataProtectionProvider protection,
    IOptions<SchedulingOptions> options,
    ILogger<ScheduledMailService> logger,
    TimeProvider? timeProvider = null,
    IMailboxGate? mailboxGate = null,
    IScheduledMailClaims? scheduledClaims = null,
    IOidcTokenClient? oidcTokens = null,
    IRefreshChains? refreshChains = null,
    RefreshTurns? refreshTurns = null,
    Vinette.Api.Audit.IAuditLog? audit = null)
{
    /// <summary>The purpose isolates these passwords from every other use of the key ring (and from the session's).</summary>
    internal const string Purpose = "Vinette.ScheduledMail.Password.v1";

    private const int MaxSubjectLength = 200;

    private readonly SchedulingOptions settings = options.Value;
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private readonly IMailboxGate gate = mailboxGate ?? new MailboxGate();
    // Who is working on a message right now (sending, cancelling, retrying, rescuing), in any instance that shares the queue (ADR-0009): only the
    // holder of a message's claim touches it. What the store says is taken (sending, cancelling) but has no live claim was left by an interrupted step
    // (the process died, or the write of the result failed) and is set right by RecoverInterruptedAsync.
    private readonly IScheduledMailClaims claims = scheduledClaims ?? new InProcessScheduledMailClaims();
    private readonly ITimeLimitedDataProtector protector = protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    /// <summary>
    /// Builds the mail now (what cannot be built is refused at once) and puts it in the queue with the password of the session, to go at <paramref name="sendAt"/>.
    /// </summary>
    /// <exception cref="ScheduleRefusedException">The time is too soon or too late, or the mailbox has too many.</exception>
    /// <exception cref="ArgumentException">The message cannot be built (no recipient, an address that is not one, ...).</exception>
    public async Task<ScheduledMail> ScheduleAsync(MailCredentials credentials, OutgoingMessage message, DateTimeOffset sendAt, CancellationToken cancellationToken, string? onBehalfOf = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(message);
        var now = time.GetUtcNow();
        if (sendAt < now + settings.MinDelay)
        {
            throw new ScheduleRefusedException(ScheduleRefusal.TooSoon, "The time is too soon.");
        }

        if (sendAt > now + settings.MaxDelay)
        {
            throw new ScheduleRefusedException(ScheduleRefusal.TooLate, "The time is too far ahead.");
        }

        // SSO mode: the message waits with the refresh token, so it can go no later than that token lives (ADR-0012). Without one it cannot wait at all.
        var oauth = credentials.Kind == MailAuthKind.OAuth;
        if (oauth && ((credentials.RefreshToken is null && credentials.RefreshChainId is null) || sendAt > (credentials.RefreshValidUntil ?? now) - TimeSpan.FromMinutes(1)))
        {
            throw new ScheduleRefusedException(ScheduleRefusal.TooLate, "The time is later than the sign-in lasts.");
        }

        // A message that refers to a refresh chain takes the turn of the chain first, then the mailbox (always in this order): so the chain cannot be removed by
        // a sign-out between the look at it and the message being in the queue, and a chain that is already gone is noticed (ADR-0017).
        await using var chainTurn = oauth && credentials.RefreshChainId is { } chainId && refreshTurns is not null
            ? await refreshTurns.EnterAsync(chainId, cancellationToken).ConfigureAwait(false)
            : null;
        if (chainTurn is not null && refreshChains is not null && await refreshChains.ReadAsync(credentials.RefreshChainId!, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new ScheduleRefusedException(ScheduleRefusal.TooLate, "The sign-in is over.");
        }

        // Counting and adding are one step per mailbox: two requests at the border would both see room and both add (this instance is the only writer).
        await using var turn = await gate.EnterAsync(credentials.Address, cancellationToken).ConfigureAwait(false);
        var waitingItems = (await store.ListAsync(credentials.Address, cancellationToken).ConfigureAwait(false)).Where(m => m.State != ScheduledState.Failed).ToList();
        if (waitingItems.Count >= settings.MaxPerMailbox)
        {
            throw new ScheduleRefusedException(ScheduleRefusal.TooMany, "There are too many scheduled messages.");
        }

        var composed = composer.Compose(message with { Date = sendAt });
        if (waitingItems.Sum(m => m.Size) + composed.Raw.Length > settings.MaxBytesPerMailbox)
        {
            throw new ScheduleRefusedException(ScheduleRefusal.TooMany, "The scheduled messages are too large together.");
        }

        // The password lives until the message is due, the time to try again and a day over; after that nobody can read it, file or no file.
        var lifetime = sendAt - now + settings.RetryFor + TimeSpan.FromDays(1);
        var item = new ScheduledMail(
            Guid.NewGuid().ToString("N"),
            credentials.Address,
            sendAt,
            now,
            Shorten(message.Subject),
            message.To,
            message.Cc,
            message.Bcc,
            composed.MessageId,
            ProtectedPassword: protector.Protect(oauth ? credentials.RefreshChainId ?? credentials.RefreshToken! : credentials.Password, lifetime),
            OAuth: oauth,
            ChainId: oauth ? credentials.RefreshChainId : null,
            Size: composed.Raw.Length,
            OnBehalfOf: onBehalfOf,
            Sender: composed.Envelope.From);
        await turn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false); // the count above holds only while the turn does (ADR-0014)
        if (chainTurn is not null)
        {
            await chainTurn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
        }

        await store.AddAsync(item, composed.Raw, cancellationToken).ConfigureAwait(false);

        // A second look (ADR-0019): a holder that stood still past its turn may have counted while another one added. Whoever finds the mailbox over its
        // limit takes its own message back out; when two do this together both may step back, which is safe (the person tries again).
        var added = (await store.ListAsync(credentials.Address, cancellationToken).ConfigureAwait(false)).Count(m => m.State != ScheduledState.Failed);
        if (added > settings.MaxPerMailbox)
        {
            _ = await store.RemoveAsync(credentials.Address, item.Id, cancellationToken).ConfigureAwait(false);
            throw new ScheduleRefusedException(ScheduleRefusal.TooMany, "There are too many scheduled messages.");
        }

        return item;
    }

    /// <summary>
    /// The scheduled messages of the mailbox, soonest first. A message that could not be sent and still waits (the mail would not take the password,
    /// so nothing could be done then) is put in the drafts folder now, by this session.
    /// </summary>
    public async Task<IReadOnlyList<ScheduledMail>> ListAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var items = await store.ListAsync(credentials.Address, cancellationToken).ConfigureAwait(false);
        var rescued = false;
        foreach (var item in items.Where(i => i.State == ScheduledState.Failed && !i.InDrafts))
        {
            // One instance at a time: two would put the same text in the drafts twice.
            await using var claim = await claims.TryClaimAsync(item.Id, cancellationToken).ConfigureAwait(false);
            if (claim is not null)
            {
                rescued |= await RescueAsync(credentials, item, claim, cancellationToken).ConfigureAwait(false);
            }
        }

        return rescued ? await store.ListAsync(credentials.Address, cancellationToken).ConfigureAwait(false) : items;
    }

    /// <summary>
    /// Cancels a scheduled message: it goes back among the drafts (the text is not lost) and leaves the queue. A note of a failure is simply removed.
    /// </summary>
    public async Task<CancelOutcome> CancelAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var item = await store.GetAsync(credentials.Address, id, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return CancelOutcome.NotFound;
        }

        if (item.State is ScheduledState.Sending or ScheduledState.Cancelling)
        {
            return CancelOutcome.BeingSent; // it is on its way (or someone else is cancelling it): it can no longer be taken back
        }

        // The claim comes first: of the sender and this call, whoever holds it has the message, the other stands aside (and a call that did not get it
        // gives nothing back that is not its own). Without it the sender could take the message between the look above and the removal below, and a
        // "cancelled" message would go out.
        await using var claim = await claims.TryClaimAsync(item.Id, cancellationToken).ConfigureAwait(false);
        if (claim is null)
        {
            return CancelOutcome.BeingSent;
        }

        // Looked at again now that the message is ours: it may have been sent, cancelled or taken since the first look.
        if (await store.GetAsync(credentials.Address, id, cancellationToken).ConfigureAwait(false) is not { } current)
        {
            return CancelOutcome.NotFound;
        }

        if (current.State is ScheduledState.Sending or ScheduledState.Cancelling)
        {
            return CancelOutcome.BeingSent;
        }

        item = current;
        if (!claim.IsHeld)
        {
            return CancelOutcome.BeingSent; // the claim was lost while we looked: the one who has it now decides
        }

        var cancelling = await store.TryWriteAsync(item with { State = ScheduledState.Cancelling }, item.State, CancellationToken.None).ConfigureAwait(false);
        if (cancelling is null)
        {
            return await store.GetAsync(credentials.Address, id, cancellationToken).ConfigureAwait(false) is null ? CancelOutcome.NotFound : CancelOutcome.BeingSent;
        }

        if (!item.InDrafts && await store.ReadRawAsync(item.Id, cancellationToken).ConfigureAwait(false) is { } raw)
        {
            if (!claim.IsHeld)
            {
                ClaimLost(logger); // stalled past the lease: the message stays "being cancelled" for whoever took over (it is set right as interrupted)
                return CancelOutcome.BeingSent;
            }

            try
            {
                if (!await AppendDraftAsync(credentials, composer.AddHiddenRecipients(raw, item.Bcc), cancellationToken).ConfigureAwait(false))
                {
                    _ = await store.TryWriteAsync(item with { Revision = cancelling.Revision }, ScheduledState.Cancelling, CancellationToken.None).ConfigureAwait(false); // it stays as it was
                    return CancelOutcome.NoDraftsFolder;
                }
            }
            catch
            {
                _ = await store.TryWriteAsync(item with { Revision = cancelling.Revision }, ScheduledState.Cancelling, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        if (!claim.IsHeld)
        {
            ClaimLost(logger); // the draft is made: whoever took over finds "being cancelled" and keeps it as interrupted, the text is in the drafts either way
            return CancelOutcome.Cancelled;
        }

        _ = await store.RemoveAsync(credentials.Address, item.Id, CancellationToken.None).ConfigureAwait(false);
        await claims.ForgetAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
        return CancelOutcome.Cancelled;
    }

    /// <summary>
    /// For "sign out everywhere": every message still waiting in the queue goes back among the drafts, so that nothing goes out in the name of a mailbox
    /// whose owner has just said that a device or a cookie is no longer theirs, and nothing is lost either. A message that is being sent at this moment
    /// cannot be taken back and stays. Never throws for one message that cannot be returned (the sign-out must go on); the number returned is the result.
    /// </summary>
    public async Task<int> ReturnAllToDraftsAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var returned = 0;
        foreach (var item in await store.ListAsync(credentials.Address, cancellationToken).ConfigureAwait(false))
        {
            if (item.State is ScheduledState.Failed or ScheduledState.Sending or ScheduledState.Cancelling)
            {
                continue;
            }

            try
            {
                if (await CancelAsync(credentials, item.Id, cancellationToken).ConfigureAwait(false) == CancelOutcome.Cancelled)
                {
                    returned++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ReturnFailed(logger, exception.GetType().Name);
            }
        }

        return returned;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scheduled message could not be returned to the drafts at sign-out everywhere ({Reason}); it stays in the queue")]
    private static partial void ReturnFailed(ILogger logger, string reason);

    /// <summary>
    /// Run when the sender starts and before every round: a message that someone took (to send it or to cancel it) and that this process is not working
    /// on was left by an interrupted step. One that was being sent may have gone out, so it is kept as a failure ("send_uncertain", the mail goes to the
    /// drafts at the next sign-in) and never sent again by itself; one that was being cancelled is kept the same way ("cancel_interrupted"). A message that
    /// cannot be dealt with now (the disk failed) does not stop the others and is looked at again by the next round. Returns how many it dealt with.
    /// </summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken)
    {
        var dealt = 0;
        try
        {
            _ = await claims.SweepOrphansAsync(cancellationToken).ConfigureAwait(false); // claims of messages that are long gone
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageSkipped(logger, exception.GetType().Name);
        }

        foreach (var item in await store.ClaimedAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Somebody works on it right now (this process or another): not ours to touch. Only a message nobody holds, and that is still in a
                // taken state once it is ours, was left by a step that stopped.
                await using var claim = await claims.TryClaimAsync(item.Id, cancellationToken).ConfigureAwait(false);
                if (claim is null || await store.GetAsync(item.Mailbox, item.Id, cancellationToken).ConfigureAwait(false) is not { State: ScheduledState.Sending or ScheduledState.Cancelling } current)
                {
                    continue;
                }

                await FailAsync(current, current.State == ScheduledState.Cancelling ? "cancel_interrupted" : "send_uncertain", credentials: null, claim, cancellationToken).ConfigureAwait(false);
                dealt++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                MessageSkipped(logger, exception.GetType().Name);
            }
        }

        return dealt;
    }

    /// <summary>One refresh of the chain of a message, under its turn: the new refresh token goes into the chain, the access token into the credentials.</summary>
    /// <returns>The credentials to log in with; null when the chain ended while the provider was asked (it is not brought back, ADR-0017).</returns>
    private async Task<MailCredentials?> RefreshChainAsync(ScheduledMail item, RefreshGrant grant, SharedState.ILockLease turn, MailCredentials credentials, CancellationToken cancellationToken)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Lost);
        OAuthTokens fresh;
        try
        {
            fresh = await oidcTokens!.RefreshAsync(grant.RefreshToken, grant.ValidUntil, work.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (turn.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new SharedStateUnavailableException("The refresh lock was lost.");
        }

        await turn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
        return await refreshChains!.WriteAsync(item.ChainId!, new RefreshGrant(fresh.RefreshToken ?? grant.RefreshToken, fresh.RefreshValidUntil ?? grant.ValidUntil), cancellationToken).ConfigureAwait(false)
            ? credentials with { Password = fresh.AccessToken, Kind = MailAuthKind.OAuth }
            : null;
    }

    /// <summary>Sends the messages whose time has come (and the ones whose next try has). Returns how many it dealt with.</summary>
    public async Task<int> SendDueAsync(CancellationToken cancellationToken)
    {
        var swept = time.GetUtcNow();
        var due = await store.DueAsync(swept, cancellationToken).ConfigureAwait(false);
        AppMetrics.ScheduledSweep(due.Count, due.Count == 0 ? TimeSpan.Zero : swept - due.Min(m => m.NextAttempt ?? m.SendAt));
        foreach (var item in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await SendOneAsync(item, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One message must never stop the others, nor the application (a background service that throws takes the process down).
                // It stays in the queue as it was and is looked at again by the next round.
                MessageSkipped(logger, exception.GetType().Name);
            }
        }

        return due.Count;
    }

    private async Task SendOneAsync(ScheduledMail due, CancellationToken cancellationToken)
    {
        // Whoever holds the claim deals with the message; another instance (or a cancel) that holds it now means this round leaves it alone.
        await using var claim = await claims.TryClaimAsync(due.Id, cancellationToken).ConfigureAwait(false);
        if (claim is null)
        {
            return;
        }

        // Looked at again now that it is ours: the list was read before, and the message may have been sent, cancelled or taken since.
        if (await store.GetAsync(due.Mailbox, due.Id, cancellationToken).ConfigureAwait(false) is not { State: ScheduledState.Pending } item || item.DueAt > time.GetUtcNow())
        {
            return;
        }

        var raw = await store.ReadRawAsync(item.Id, cancellationToken).ConfigureAwait(false);
        if (raw is null)
        {
            _ = await store.RemoveAsync(item.Mailbox, item.Id, cancellationToken).ConfigureAwait(false); // cancelled meanwhile, or damaged: nothing to send
            await claims.ForgetAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        string password;
        try
        {
            password = protector.Unprotect(item.ProtectedPassword ?? string.Empty);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            // The keys are gone or the password outlived its time: nobody can log in for this message now.
            await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false);
            return;
        }

        var credentials = new MailCredentials("scheduled-" + item.Id, item.Mailbox, password);
        if (item.OAuth)
        {
            // What was kept is the refresh token: an access token is asked for now, and the mailbox is reached with that.
            if (oidcTokens is null)
            {
                await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false); // the installation no longer signs in through the provider
                return;
            }

            try
            {
                if (item.ChainId is not null)
                {
                    // The refresh token lives in the chain of the sign-in (ADR-0015): this send takes its turn on the chain, with the session that shares it.
                    if (refreshChains is null || refreshTurns is null)
                    {
                        await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    await using var turn = await refreshTurns.EnterAsync(item.ChainId, cancellationToken).ConfigureAwait(false);
                    var grant = await refreshChains.ReadAsync(item.ChainId, cancellationToken).ConfigureAwait(false);
                    if (grant is null)
                    {
                        await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false); // the chain ran out or ended
                        return;
                    }

                    // The refusal is dealt with here, under the turn: outside it a stale answer could delete a chain that someone else renewed since (ADR-0017).
                    try
                    {
                        credentials = await RefreshChainAsync(item, grant, turn, credentials, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TokenRefreshRejectedException)
                    {
                        await turn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
                        if ((await refreshChains.ReadAsync(item.ChainId, cancellationToken).ConfigureAwait(false))?.RefreshToken == grant.RefreshToken)
                        {
                            await refreshChains.DeleteAsync(item.ChainId, cancellationToken).ConfigureAwait(false); // the provider ended the sign-in: nothing to refresh with
                        }

                        await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (credentials is null)
                    {
                        await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false); // the chain ended while the provider was asked
                        return;
                    }
                }
                else
                {
                    var fresh = await oidcTokens.RefreshAsync(password, null, cancellationToken).ConfigureAwait(false);
                    credentials = credentials with { Password = fresh.AccessToken, Kind = MailAuthKind.OAuth };
                    if (fresh.RefreshToken is { } rotated && rotated != password)
                    {
                        // The provider replaced the refresh token: a later try must use the new one.
                        var keep = item.SendAt + settings.RetryFor + TimeSpan.FromDays(1) - time.GetUtcNow();
                        item = item with { ProtectedPassword = protector.Protect(rotated, keep > TimeSpan.FromHours(1) ? keep : TimeSpan.FromHours(1)) };
                    }
                }
            }
            catch (TokenRefreshRejectedException)
            {
                await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false); // the sign-in is over: the mail goes to the drafts at the next one
                return;
            }
            catch (IdentityProviderUnavailableException unavailable)
            {
                await RetryAsync(item, credentials: null, unavailable, claim, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        // The claim: written to disk BEFORE the mail is handed to the server. If the process dies between the server taking the mail and the
        // queue forgetting it, the next start finds "Sending" and keeps the message as uncertain instead of sending it a second time. It is
        // written only if the message still waits: one that was cancelled (or is being cancelled) meanwhile is not sent.
        if (!claim.IsHeld)
        {
            ClaimLost(logger); // stalled past the lease while the message was read: another instance may have it now
            return;
        }

        // Written against the revision this holder read (ADR-0016): if another has written the message since (the claim was taken over while this one stalled), this fails.
        if (await store.TryWriteAsync(item with { State = ScheduledState.Sending }, ScheduledState.Pending, CancellationToken.None).ConfigureAwait(false) is not { } sending)
        {
            return;
        }

        item = item with { Revision = sending.Revision };

        await HandOverAsync(item, raw, credentials, claim, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandOverAsync(ScheduledMail item, byte[] raw, MailCredentials credentials, IScheduledMailClaim claim, CancellationToken cancellationToken)
    {
        // The last look before the mail leaves for the server: "Sending" is written, and a holder that stalled since then (past the lease) must not send,
        // for the one who took over finds "Sending" without a live claim and keeps the message as uncertain. Not sending is the safe side of that.
        if (!claim.IsHeld)
        {
            ClaimLost(logger);
            await gateway.ReleaseAsync(credentials.SessionId, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // Out from the address the message was written from (as when it is sent at once), not from the login: that may be a saved or a shared address, or no address at all
        // (a login without a domain). A message queued by an older version has no such address and goes out from the mailbox when that is one; if it is not, nothing can be done.
        var from = item.Sender ?? item.Mailbox;
        if (!from.Contains('@', StringComparison.Ordinal))
        {
            await FailAsync(item, "sender_rejected", credentials, claim, cancellationToken).ConfigureAwait(false);
            await gateway.ReleaseAsync(credentials.SessionId, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var everyone = item.To.Concat(item.Cc).Concat(item.Bcc).Select(a => a.Address).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        try
        {
            _ = await outgoing.SendComposedAsync(credentials, new ComposedMessage(raw, new OutgoingEnvelope(from, everyone), item.MessageId), cancellationToken).ConfigureAwait(false);
            // The mail went: whoever holds the claim now, the truth is known to this call alone, so the message leaves the queue in any case.
            _ = await store.RemoveAsync(item.Mailbox, item.Id, CancellationToken.None).ConfigureAwait(false);
            await claims.ForgetAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
            suggestions.Remember(item.Mailbox, item.To.Concat(item.Cc).Concat(item.Bcc));
            AppMetrics.ScheduledSent();
            Sent(logger);
            audit?.Record(new Vinette.Api.Audit.AuditEvent("message.send", "succeeded", item.Mailbox, null, new Dictionary<string, string> { ["scheduled"] = "true", ["id"] = item.Id, ["recipients"] = everyone.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) }.WithOnBehalfOf(item.OnBehalfOf)));
        }
        catch (MailUnavailableException unavailable) when (unavailable.MessageMayHaveBeenSent)
        {
            await FailAsync(item, "send_uncertain", credentials, claim, cancellationToken).ConfigureAwait(false); // it may have gone: never sent again by itself
        }
        catch (Exception exception) when (exception is MailUnavailableException or MailBusyException)
        {
            await RetryAsync(item, credentials, exception, claim, cancellationToken).ConfigureAwait(false);
        }
        catch (MailAccessRevokedException)
        {
            await FailAsync(item, "session_revoked", credentials: null, claim, cancellationToken).ConfigureAwait(false); // the mail takes the password no more: nothing can be done with it
        }
        catch (MailRejectedException rejected)
        {
            var code = rejected.Reason switch
            {
                SendRejection.Recipient => "recipient_rejected",
                SendRejection.Sender => "sender_rejected",
                SendRejection.TooLarge => "send_too_large",
                _ => "send_refused",
            };
            await FailAsync(item, code, credentials, claim, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nobody expected this, so nobody knows whether the mail went: it is never sent again by itself, and the user finds it among the drafts.
            Unexpected(logger, exception.GetType().Name);
            await FailAsync(item, "send_uncertain", credentials, claim, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await gateway.ReleaseAsync(credentials.SessionId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RetryAsync(ScheduledMail item, MailCredentials? credentials, Exception cause, IScheduledMailClaim claim, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (now > item.SendAt + settings.RetryFor)
        {
            await FailAsync(item, "mail_unavailable", credentials, claim, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!claim.IsHeld)
        {
            ClaimLost(logger); // not ours to write any more: the one who took over finds "Sending" and keeps it as uncertain
            return;
        }

        if (await store.TryWriteAsync(item with { Attempts = item.Attempts + 1, NextAttempt = now + settings.RetryEvery }, null, CancellationToken.None).ConfigureAwait(false) is null)
        {
            ClaimLost(logger); // the message was written by another since this holder read it
            return;
        }

        WillRetry(logger, cause.GetType().Name, item.Attempts + 1);
    }

    /// <summary>
    /// The message could not be sent: it is put in the drafts folder if the session can reach it, and what remains is a note without the password
    /// (and, when the drafts folder could not be reached, with the mail, to be put there at the next sign-in).
    /// </summary>
    private async Task FailAsync(ScheduledMail item, string problem, MailCredentials? credentials, IScheduledMailClaim claim, CancellationToken cancellationToken)
    {
        if (!claim.IsHeld)
        {
            ClaimLost(logger); // a stalled holder writes nothing: the one who has the claim now records the outcome
            return;
        }

        AppMetrics.ScheduledFailed(problem);
        var inDrafts = false;
        if (credentials is not null && await store.ReadRawAsync(item.Id, cancellationToken).ConfigureAwait(false) is { } raw)
        {
            try
            {
                inDrafts = await AppendDraftAsync(credentials, composer.AddHiddenRecipients(raw, item.Bcc), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The drafts folder cannot be reached or does not take the mail (the server says NO to a full mailbox, which reaches us as
                // MailFolderNotFoundException): it stays here, to be put there at the next sign-in. The failure itself is always recorded below.
                DraftNotKept(logger, exception.GetType().Name);
            }
        }

        if (!claim.IsHeld)
        {
            ClaimLost(logger); // lost while the draft was made: the draft stays, the record is the new holder's
            return;
        }

        var failed = item with { State = ScheduledState.Failed, Problem = problem, InDrafts = inDrafts, ProtectedPassword = null, NextAttempt = null };
        if (await store.TryWriteAsync(failed, null, CancellationToken.None).ConfigureAwait(false) is not null && inDrafts)
        {
            await store.DropRawAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
        }

        Failed(logger, problem, inDrafts);
    }

    /// <summary>Puts a failed message that still waits in the drafts folder; true if it did.</summary>
    private async Task<bool> RescueAsync(MailCredentials credentials, ScheduledMail item, IScheduledMailClaim claim, CancellationToken cancellationToken)
    {
        if (await store.ReadRawAsync(item.Id, cancellationToken).ConfigureAwait(false) is not { } raw)
        {
            return false;
        }

        if (!claim.IsHeld)
        {
            ClaimLost(logger);
            return false;
        }

        try
        {
            if (!await AppendDraftAsync(credentials, composer.AddHiddenRecipients(raw, item.Bcc), cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false; // the next time (a server that is away, busy, or says NO to the draft)
        }

        if (!claim.IsHeld)
        {
            ClaimLost(logger); // another instance has the message now: it records the draft (or not) itself
            return false;
        }

        if (await store.TryWriteAsync(item with { InDrafts = true }, null, cancellationToken).ConfigureAwait(false) is null)
        {
            ClaimLost(logger); // written by another since it was read: the mail stays for whoever records the draft
            return false;
        }

        await store.DropRawAsync(item.Id, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Keeps the mail in the drafts folder as a draft, once (never repeated by the gateway); false if the mailbox has no drafts folder.</summary>
    private async Task<bool> AppendDraftAsync(MailCredentials credentials, ReadOnlyMemory<byte> raw, CancellationToken cancellationToken) =>
        await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token).ConfigureAwait(false)); // the same roles as the sidebar shows
                var drafts = folders.FirstOrDefault(f => f.Role == FolderRole.Drafts && f.CanContainMessages);
                if (drafts is null)
                {
                    return false;
                }

                _ = await session.AppendMessageAsync(drafts.Path, raw, seen: true, draft: true, time.GetUtcNow(), token).ConfigureAwait(false);
                return true;
            },
            cancellationToken,
            safeToRepeat: false).ConfigureAwait(false);

    private static string Shorten(string? subject)
    {
        var text = new string([.. (subject ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c)]);
        return text.Length > MaxSubjectLength ? text[..MaxSubjectLength] : text;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A scheduled message was sent")]
    private static partial void Sent(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scheduled message could not be sent ({Problem}); put in the drafts folder: {InDrafts}")]
    private static partial void Failed(ILogger logger, string problem, bool inDrafts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scheduled message could not be sent now ({Reason}); try number {Attempt} is due later")]
    private static partial void WillRetry(ILogger logger, string reason, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending a scheduled message failed in a way that was not expected ({Reason}); it is kept as uncertain")]
    private static partial void Unexpected(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "A scheduled message could not be dealt with ({Reason}); it stays in the queue")]
    private static partial void MessageSkipped(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A scheduled message's claim was lost (this instance stalled for longer than the lease); it leaves the message to the instance that took it over")]
    private static partial void ClaimLost(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A failed scheduled message could not be put in the drafts folder ({Reason}); it waits for the next sign-in")]
    private static partial void DraftNotKept(ILogger logger, string reason);
}
