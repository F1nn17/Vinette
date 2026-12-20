namespace Vinette.Core.Tokens;

/// <summary>What a token may do (VIN-234). Everything not named here is refused.</summary>
public enum AppTokenScope
{
    /// <summary>Read mail: folders, messages, search, attachments, export.</summary>
    Read,

    /// <summary>Everything <see cref="Read"/> may, and send mail.</summary>
    Send,
}

/// <summary>
/// The webhook of a token: an https address that is called when a message arrives. The secret that signs the calls is kept encrypted (the server must have it to sign) and shown to the
/// user once, when it is made.
/// </summary>
/// <param name="Url">The https address.</param>
/// <param name="ProtectedSecret">The signing secret, encrypted with the credential protector.</param>
/// <param name="IncludeSender">Whether the sender's address goes into the call (off by default).</param>
/// <param name="IncludeSubject">Whether the subject goes into the call (off by default).</param>
/// <param name="CreatedAt">When it was set.</param>
/// <param name="DisabledAt">When it was switched off because the address did not answer, or null while it is on.</param>
public sealed record AppTokenWebhook(string Url, byte[] ProtectedSecret, bool IncludeSender, bool IncludeSubject, DateTimeOffset CreatedAt, DateTimeOffset? DisabledAt = null);

/// <summary>
/// A token for scripts and integrations (VIN-234, ADR-0030). The secret itself is never kept: only <see cref="SecretHash"/> (SHA-256 of a 256-bit random value). To open the
/// mailbox without a browser the server must hold the password, so the token keeps it encrypted (Data Protection, as a session does), for as long as the token lives.
/// </summary>
/// <param name="Id">Identifies the token (8 hex characters; part of the token text, not a secret).</param>
/// <param name="Name">The user's name for it ("backup script").</param>
/// <param name="Scope">What it may do.</param>
/// <param name="Address">The mailbox it opens.</param>
/// <param name="ProtectedPassword">The mailbox password, encrypted.</param>
/// <param name="SecretHash">SHA-256 of the secret part of the token.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="ExpiresAt">When it stops working. Always set.</param>
/// <param name="LastUsedAt">The last time it was used (approximately: it is recorded at most every few minutes).</param>
/// <param name="Webhook">Its webhook, if any.</param>
public sealed record AppTokenRecord(
    string Id,
    string Name,
    AppTokenScope Scope,
    string Address,
    byte[] ProtectedPassword,
    byte[] SecretHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastUsedAt = null,
    AppTokenWebhook? Webhook = null)
{
    /// <summary>Redacted: the password blob and the hash must not reach logs.</summary>
    public override string ToString() => $"AppTokenRecord {{ Id = {Id}, Scope = {Scope}, ProtectedPassword = ***, SecretHash = *** }}";
}

/// <summary>What happened to an attempt to add a token.</summary>
public enum AddTokenResult
{
    Added,
    TooMany,
}

/// <summary>Where the tokens are kept: one document per mailbox.</summary>
public interface IAppTokenStore
{
    /// <summary>The tokens of a mailbox (live and run out), oldest first.</summary>
    Task<IReadOnlyList<AppTokenRecord>> ListAsync(string address, CancellationToken cancellationToken);

    /// <summary>One token by its mailbox part (as it is in the token text) and id; null when there is none.</summary>
    Task<AppTokenRecord?> FindAsync(string mailboxPart, string id, CancellationToken cancellationToken);

    /// <summary>Adds a token unless the mailbox already has <paramref name="max"/> live ones (<paramref name="now"/> decides which are live).</summary>
    Task<AddTokenResult> AddAsync(AppTokenRecord token, int max, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes a token; false when there was none.</summary>
    Task<bool> RemoveAsync(string address, string id, CancellationToken cancellationToken);

    /// <summary>Removes the tokens of a mailbox that <paramref name="pick"/> picks; returns their ids.</summary>
    Task<IReadOnlyList<string>> RemoveWhereAsync(string address, Func<AppTokenRecord, bool> pick, CancellationToken cancellationToken);

    /// <summary>Changes a token; null when there is none.</summary>
    Task<AppTokenRecord?> UpdateAsync(string address, string id, Func<AppTokenRecord, AppTokenRecord> change, CancellationToken cancellationToken);

    /// <summary>Every token that has a webhook (all mailboxes): what the webhook service goes through.</summary>
    Task<IReadOnlyList<AppTokenRecord>> ListWithWebhooksAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Removes, in every mailbox, the tokens that ran out at or before <paramref name="expiredBefore"/>, with the encrypted password they hold (VIN-275); returns what was removed.
    /// Safe to repeat: a second call finds nothing.
    /// </summary>
    Task<IReadOnlyList<AppTokenRecord>> RemoveExpiredAsync(DateTimeOffset expiredBefore, CancellationToken cancellationToken);

    /// <summary>The part of a token's text that tells which mailbox's document it is in.</summary>
    string MailboxPart(string address);
}
