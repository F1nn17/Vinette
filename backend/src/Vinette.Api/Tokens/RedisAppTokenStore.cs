using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Tokens;
using Document = Vinette.Api.Tokens.FileAppTokenStore.Document;

namespace Vinette.Api.Tokens;

/// <summary>
/// The tokens in Redis, for several instances (VIN-276, ADR-0032; the answer to N-01 of the audit of 2026-12-20). One document per mailbox, as in the files (the same JSON, so a file can be
/// imported as it is and exported back), kept by <see cref="RedisCasDocuments"/>: every change is made on the newest version and written only if the version is still the one it was made
/// from (compare-and-set in one Lua script). That settles every race of N-01 the same way, because a stale writer is refused and redoes its change on what is there now:
/// <list type="bullet">
/// <item>a token that was revoked cannot come back: "last used" and every other change look for the token in the newest document, find none and write nothing;</item>
/// <item>the cap of tokens per mailbox is counted in the newest document, so two instances cannot both make the last one;</item>
/// <item>a new password (<c>RekeyAsync</c>), a new webhook and the switch-off of an old one cannot overwrite each other.</item>
/// </list>
/// <para>
/// The moment of revocation is the commit of the script that removes the token: from the moment <c>RemoveAsync</c> returns, every <c>FindAsync</c> on any instance reads the primary and
/// finds nothing, so every new request with that token gets 401. A request that was already let in before the commit finishes (it holds a connection and is not cut off); the encrypted
/// password it holds stays only in memory until it ends. Nothing is cached between requests: there is no copy that could outlive the revoke. Redis away or a document written by
/// someone else that cannot be read: <see cref="SharedStateUnavailableException"/> / <see cref="AppTokensUnavailableException"/>, nothing is changed.
/// </para>
/// </summary>
public sealed class RedisAppTokenStore(RedisCasDocuments documents, ISecurityJournal? journal = null) : IAppTokenStore, ISecurityReplay
{
    /// <summary>The kind of document in <see cref="RedisCasDocuments"/>.</summary>
    public const string Kind = "app-tokens";

    private const int MaxAttempts = 40;
    private const int MaxDocumentBytes = 1024 * 1024;

    /// <summary>For tests only: runs between reading a document and writing the change, to let another instance in.</summary>
    internal Func<Task>? AfterRead { get; set; }

    public string MailboxPart(string address) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(MailboxKey.Of(address))))[..32];

    private static bool IsPart(string part) => part.Length == 32 && part.All(char.IsAsciiHexDigitLower);

    /// <summary>Whether bytes are a token document (an import must not take in what it cannot read).</summary>
    internal static bool IsDocument(byte[] bytes) => FileAppTokenStore.Format.IsReadable(bytes);

    public async Task<IReadOnlyList<AppTokenRecord>> ListAsync(string address, CancellationToken cancellationToken) =>
        (await ReadAsync(MailboxPart(address), cancellationToken).ConfigureAwait(false)).Document.Tokens;

    public async Task<AppTokenRecord?> FindAsync(string mailboxPart, string id, CancellationToken cancellationToken)
    {
        if (!IsPart(mailboxPart))
        {
            return null;
        }

        return (await ReadAsync(mailboxPart, cancellationToken).ConfigureAwait(false)).Document.Tokens.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
    }

    public async Task<AddTokenResult> AddAsync(AppTokenRecord token, int max, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        var result = AddTokenResult.Added;
        await ChangeAsync(
            MailboxPart(token.Address),
            document =>
            {
                result = AddTokenResult.Added;
                var changed = document.Tokens.RemoveAll(t => t.ExpiresAt <= now) > 0;
                if (document.Tokens.Count >= max)
                {
                    result = AddTokenResult.TooMany;
                    return changed;
                }

                document.Tokens.Add(token);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<bool> RemoveAsync(string address, string id, CancellationToken cancellationToken)
    {
        var removed = false;
        var part = MailboxPart(address);
        await ChangeAsync(
            part,
            document =>
            {
                removed = document.Tokens.RemoveAll(t => string.Equals(t.Id, id, StringComparison.Ordinal)) > 0;
                return removed;
            },
            cancellationToken,
            () => removed ? [new SecurityRecord(SecurityOps.TokenRevoke, part, id)] : []).ConfigureAwait(false);
        return removed;
    }

    public async Task<IReadOnlyList<string>> RemoveWhereAsync(string address, Func<AppTokenRecord, bool> pick, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pick);
        var gone = new List<string>();
        var part = MailboxPart(address);
        await ChangeAsync(
            part,
            document =>
            {
                gone.Clear();
                foreach (var token in document.Tokens.Where(pick).ToList())
                {
                    _ = document.Tokens.Remove(token);
                    gone.Add(token.Id);
                }

                return gone.Count > 0;
            },
            cancellationToken,
            () => [.. gone.Select(id => new SecurityRecord(SecurityOps.TokenRevoke, part, id))]).ConfigureAwait(false);
        return gone;
    }

    public async Task<AppTokenRecord?> UpdateAsync(string address, string id, Func<AppTokenRecord, AppTokenRecord> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        AppTokenRecord? updated = null;
        await ChangeAsync(
            MailboxPart(address),
            document =>
            {
                updated = null;
                var index = document.Tokens.FindIndex(t => string.Equals(t.Id, id, StringComparison.Ordinal));
                if (index < 0)
                {
                    return false; // gone (revoked, run out): nothing is written, so nothing is brought back
                }

                updated = change(document.Tokens[index]);
                document.Tokens[index] = updated;
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<IReadOnlyList<AppTokenRecord>> ListWithWebhooksAsync(CancellationToken cancellationToken)
    {
        var found = new List<AppTokenRecord>();
        foreach (var part in await documents.IdsAsync(Kind, cancellationToken).ConfigureAwait(false))
        {
            found.AddRange((await ReadAsync(part, cancellationToken).ConfigureAwait(false)).Document.Tokens.Where(t => t.Webhook is not null));
        }

        return found;
    }

    public async Task<IReadOnlyList<AppTokenRecord>> RemoveExpiredAsync(DateTimeOffset expiredBefore, CancellationToken cancellationToken)
    {
        var removed = new List<AppTokenRecord>();
        foreach (var part in await documents.IdsAsync(Kind, cancellationToken).ConfigureAwait(false))
        {
            var gone = new List<AppTokenRecord>();
            await ChangeAsync(
                part,
                document =>
                {
                    gone.Clear();
                    gone.AddRange(document.Tokens.Where(t => t.ExpiresAt <= expiredBefore));
                    _ = document.Tokens.RemoveAll(t => t.ExpiresAt <= expiredBefore);
                    return gone.Count > 0;
                },
                cancellationToken).ConfigureAwait(false);
            removed.AddRange(gone);
        }

        return removed;
    }

    bool ISecurityReplay.Covers(string op) => op == SecurityOps.TokenRevoke;

    async Task<ReplayOutcome> ISecurityReplay.ReplayAsync(SecurityRecord record, CancellationToken cancellationToken)
    {
        if (!IsPart(record.Subject))
        {
            return ReplayOutcome.Unchanged;
        }

        var removed = false;
        await ChangeAsync(
            record.Subject,
            document => removed = document.Tokens.RemoveAll(t => string.Equals(t.Id, record.Value, StringComparison.Ordinal)) > 0,
            cancellationToken).ConfigureAwait(false);
        return removed ? ReplayOutcome.Applied : ReplayOutcome.Unchanged;
    }

    private async Task<(long Version, Document Document)> ReadAsync(string part, CancellationToken cancellationToken)
    {
        var stored = await documents.ReadAsync(Kind, part, cancellationToken).ConfigureAwait(false);
        if (stored.Bytes is null)
        {
            return (stored.Version, new Document([]));
        }

        try
        {
            return (stored.Version, FileAppTokenStore.Format.Deserialize(stored.Bytes) ?? throw new JsonException("The document is empty."));
        }
        catch (JsonException exception)
        {
            // Neither the name nor the content goes into the message: only that this document cannot be trusted.
            throw new AppTokensUnavailableException("A token document is damaged.", exception);
        }
    }

    /// <summary>
    /// Reads the newest document, lets <paramref name="change"/> change it (it says whether it did), and writes it if nobody changed it in between. When someone did, the whole step is
    /// made again on the new document, so <paramref name="change"/> must start from scratch each time (it may run several times). A cancelled caller stops before the write; a write
    /// that was sent is decided by Redis alone.
    /// </summary>
    private async Task ChangeAsync(string part, Func<Document, bool> change, CancellationToken cancellationToken, Func<IReadOnlyList<SecurityRecord>>? narrowed = null)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (version, document) = await ReadAsync(part, cancellationToken).ConfigureAwait(false);
            if (AfterRead is { } pause)
            {
                await pause().ConfigureAwait(false);
            }

            if (!change(document))
            {
                return;
            }

            var bytes = document.Tokens.Count == 0 ? Array.Empty<byte>() : FileAppTokenStore.Format.Serialize(document);
            if (bytes.Length > MaxDocumentBytes)
            {
                throw new AppTokensUnavailableException("The document is too large.");
            }

            var records = narrowed?.Invoke() ?? [];
            var primary = journal?.Primary;
            bool written;
            try
            {
                written = await documents.TryWriteAsync(Kind, part, version, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (SharedStateUnavailableException) when (journal is not null && records.Count > 0)
            {
                // The answer was lost, the write may be made: the revocation is journalled all the same (VIN-341).
                await journal.WrittenAsync(Kind, primary, records).ConfigureAwait(false);
                throw;
            }

            if (written)
            {
                if (journal is not null && records.Count > 0)
                {
                    await journal.WrittenAsync(Kind, primary, records).ConfigureAwait(false);
                }

                return;
            }

            // Somebody else changed it first: a short, different pause per attempt, then the same step on what is there now.
            await Task.Delay(Random.Shared.Next(1, 5 + attempt), cancellationToken).ConfigureAwait(false);
        }

        throw new SharedStateUnavailableException("The token document is too busy; try again.");
    }
}
