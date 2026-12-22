using Vinette.Core.Mail;

namespace Vinette.Core.Scheduling;

/// <summary>Where a scheduled message is.</summary>
public enum ScheduledState
{
    /// <summary>Waits for its time (or for the next try).</summary>
    Pending,

    /// <summary>
    /// It is being handed to the mail server right now. Written before the mail is handed over and replaced by the result afterwards; one found in this
    /// state at start was interrupted (the process died) and nobody knows whether the mail went: it is never sent again by itself.
    /// </summary>
    Sending,

    /// <summary>
    /// The user is cancelling it this moment: its mail goes among the drafts and the message leaves the queue. Written before the draft is made, so that the
    /// sender can no longer take the message (a message is either sent or cancelled, never both); one found in this state at start was interrupted.
    /// </summary>
    Cancelling,

    /// <summary>It could not be sent. What remains is a note for the user: the message itself was put in the drafts folder, or, if the mail would not take the password any more, still waits here without the password to be put there at the next sign-in.</summary>
    Failed,
}

/// <summary>A message that is sent later (ADR-0008).</summary>
/// <param name="Id">Opaque id.</param>
/// <param name="Mailbox">The mailbox it goes from.</param>
/// <param name="SendAt">When it goes.</param>
/// <param name="CreatedAt">When it was scheduled.</param>
/// <param name="Subject">The subject, for the list.</param>
/// <param name="To">The main recipients, for the list.</param>
/// <param name="Cc">The copy recipients.</param>
/// <param name="Bcc">The hidden recipients: not in the mail, kept so that a message put back among the drafts keeps them.</param>
/// <param name="MessageId">The Message-ID of the mail.</param>
/// <param name="State">Waiting, being sent, or failed.</param>
/// <param name="Attempts">How many times sending was tried and the mail server could not be reached.</param>
/// <param name="NextAttempt">When the next try is due; absent for the first one (at <paramref name="SendAt"/>).</param>
/// <param name="Problem">For a failed message: a short code of what went wrong (a code of the API, for the screen to explain).</param>
/// <param name="InDrafts">For a failed message: it was put in the drafts folder (otherwise it still waits here, without a password).</param>
/// <param name="ProtectedPassword">The mailbox password, encrypted with a limited life (ADR-0008); absent once it is no longer needed. Never leaves the server. In the SSO mode (<paramref name="OAuth"/>) it is the refresh token.</param>
/// <param name="OAuth">The mailbox is reached with a token of the identity provider (ADR-0012): <paramref name="ProtectedPassword"/> is the refresh token, and a fresh access token is asked for when the message is sent.</param>
/// <param name="ChainId">SSO mode with a refresh chain (ADR-0015): the chain the message asks for a fresh access token; <paramref name="ProtectedPassword"/> then holds nothing of use. Null for messages that carry the token (0.1.4).</param>
/// <param name="Revision">How many times the description has been replaced (ADR-0016). A write names the revision it read; if another has written since, it is refused, so a holder that stalled cannot overwrite what the one who took over has done.</param>
/// <param name="Size">The size of the mail in bytes, counted against <c>Scheduling:MaxBytesPerMailbox</c> (0 for a message queued before it was recorded).</param>
/// <param name="Sender">The address the message goes out from (the envelope sender): the one it was written from, which may be a saved or a shared address and need not be the login. Null for a message queued before it was kept; those go out from <paramref name="Mailbox"/> when that is an address.</param>
public sealed record ScheduledMail(
    string Id,
    string Mailbox,
    DateTimeOffset SendAt,
    DateTimeOffset CreatedAt,
    string Subject,
    IReadOnlyList<MailAddressInfo> To,
    IReadOnlyList<MailAddressInfo> Cc,
    IReadOnlyList<MailAddressInfo> Bcc,
    string MessageId,
    ScheduledState State = ScheduledState.Pending,
    int Attempts = 0,
    DateTimeOffset? NextAttempt = null,
    string? Problem = null,
    bool InDrafts = false,
    string? ProtectedPassword = null,
    bool OAuth = false,
    string? ChainId = null,
    int Revision = 0,
    long Size = 0,
    string? OnBehalfOf = null,
    string? Sender = null)
{
    /// <summary>When the message is next due: the next try, or the time it was scheduled for.</summary>
    public DateTimeOffset DueAt => NextAttempt ?? SendAt;
}

/// <summary>Keeps the messages that are sent later: the description of each and the mail itself.</summary>
public interface IScheduledMailStore
{
    /// <summary>Keeps a new message and its mail.</summary>
    Task AddAsync(ScheduledMail item, ReadOnlyMemory<byte> raw, CancellationToken cancellationToken);

    /// <summary>The scheduled messages of the mailbox, soonest first (failed ones too).</summary>
    Task<IReadOnlyList<ScheduledMail>> ListAsync(string mailbox, CancellationToken cancellationToken);

    /// <summary>One of the mailbox's messages; null if there is none (or it belongs to another mailbox).</summary>
    Task<ScheduledMail?> GetAsync(string mailbox, string id, CancellationToken cancellationToken);

    /// <summary>The messages, of every mailbox, that wait and whose time has come.</summary>
    Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The messages, of every mailbox, that someone has taken: being sent (<see cref="ScheduledState.Sending"/>) or being cancelled (<see cref="ScheduledState.Cancelling"/>).</summary>
    Task<IReadOnlyList<ScheduledMail>> ClaimedAsync(CancellationToken cancellationToken);

    /// <summary>The mail of a message; null if it has none (any more).</summary>
    Task<byte[]?> ReadRawAsync(string id, CancellationToken cancellationToken);

    /// <summary>Replaces the description of a message that exists (the mail is not touched); false if it is gone.</summary>
    Task<bool> UpdateAsync(ScheduledMail item, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the description of a message only if it is still in the state <paramref name="expected"/> (the mail is not touched): one step, so that of two
    /// who want the same message, one wins. False if the message is gone or is in another state.
    /// </summary>
    Task<bool> UpdateIfStateAsync(ScheduledMail item, ScheduledState expected, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the description only if it is still the one <paramref name="item"/> was read as (its <see cref="ScheduledMail.Revision"/>), and, when
    /// <paramref name="expected"/> is given, still in that state (ADR-0016). Of two writers that read the same revision, one wins, in whatever process.
    /// </summary>
    /// <returns>The description as written (the next revision); null when the message is gone, changed since it was read, or is in another state.</returns>
    Task<ScheduledMail?> TryWriteAsync(ScheduledMail item, ScheduledState? expected, CancellationToken cancellationToken);

    /// <summary>Removes the message, its mail and its password; false if there was none.</summary>
    Task<bool> RemoveAsync(string mailbox, string id, CancellationToken cancellationToken);

    /// <summary>Removes the mail of a message and keeps its description (a failed one that was put in the drafts folder).</summary>
    Task DropRawAsync(string id, CancellationToken cancellationToken);
}

/// <summary>
/// Who is working on a scheduled message right now (ADR-0009): a claim with a lease, kept where every instance can see it. Whoever holds the claim
/// is the only one who sends, cancels, retries or rescues the message; the others stand aside. A holder that dies loses the claim when the lease
/// runs out, so a message is never stuck, and nobody who finds a message in the state "being sent" without a live claim has to guess.
/// </summary>
public interface IScheduledMailClaims
{
    /// <summary>Takes the claim on a message; null if somebody else holds a live one. Dispose the result to give the claim back.</summary>
    Task<IScheduledMailClaim?> TryClaimAsync(string id, CancellationToken cancellationToken);

    /// <summary>Whether somebody (this process or another) holds a live claim on the message.</summary>
    Task<bool> IsClaimedAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Forgets every claim of a message that has left the queue (sent, cancelled, removed). A claim given back is not deleted but kept as a spent one,
    /// so that the numbering of the claims of a message only grows while the message lives (ADR-0009); this removes those once the message is gone.
    /// </summary>
    Task ForgetAsync(string id, CancellationToken cancellationToken);

    /// <summary>Removes the claims of messages that are no longer in the queue and were left behind (a crash between the removal and <see cref="ForgetAsync"/>). Returns how many it removed.</summary>
    Task<int> SweepOrphansAsync(CancellationToken cancellationToken);
}

/// <summary>A claim on one message. It is kept alive (renewed) while it is held; disposing gives it back, and only its holder can.</summary>
public interface IScheduledMailClaim : IAsyncDisposable
{
    /// <summary>
    /// Whether this holder is still the only one working on the message, checked against the shared place now: false once the lease could not be kept
    /// (another instance took the claim over, or the renewals did not get through until the lease ran out). Ask it right before every step that changes
    /// the message or reaches the outside (the mail server): a holder that stalled for longer than the lease must not go on as if nothing happened.
    /// </summary>
    bool IsHeld { get; }
}
