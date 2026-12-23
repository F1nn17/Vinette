using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vinette.Api.SharedState;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>
/// The second-factor documents in Redis, for several instances (VIN-276, ADR-0032; N-06 of the audit of 2026-12-20). One document per mailbox, as in the files (the same JSON), kept by
/// <see cref="RedisCasDocuments"/>: <see cref="UpdateAsync"/> reads the newest version, applies the change and writes it only if the version is still the one it was made from. The check of a
/// code and its bookkeeping (the period of an authenticator code, a recovery code used up, the counter of a passkey, the credential generation when a factor is added, removed or the codes
/// are made again) are one change, so of two instances that get the same code at the same moment exactly one commits it; the other redoes the change on the new document, finds the code
/// used and refuses it. A sign-in is let through only after <see cref="UpdateAsync"/> has returned, that is, after the commit. The lock of a file store (and its lease that can run out
/// between the check and the write) is not needed: nothing here depends on how long a step takes.
/// <para>
/// Redis away, or a document that cannot be read: <see cref="TwoFactorUnavailableException"/> (the sign-in waits, it does not turn the second step off), nothing is changed.
/// </para>
/// </summary>
public sealed class RedisTwoFactorStore(RedisCasDocuments documents, ISecurityJournal? journal = null) : ITwoFactorStore, ISecurityReplay
{
    /// <summary>The kind of document in <see cref="RedisCasDocuments"/>.</summary>
    public const string Kind = "two-factor";

    private const int MaxAttempts = 40;
    private const int MaxDocumentBytes = 256 * 1024;

    /// <summary>For tests only: runs between reading a document and writing the change, to let another instance in.</summary>
    internal Func<Task>? AfterRead { get; set; }

    /// <summary>The name of a mailbox's document: the SHA-256 of the mailbox key (what names a file in the file store).</summary>
    public static string IdOf(string mailbox)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailbox);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Vinette.Core.Mail.MailboxKey.Of(mailbox))));
    }

    /// <summary>Whether bytes are a second-factor document (an import must not take in what it cannot read).</summary>
    internal static bool IsDocument(byte[] bytes) => FileTwoFactorStore.Format.IsReadable(bytes);

    public async Task<TwoFactorRecord> GetAsync(string mailbox, CancellationToken cancellationToken) =>
        (await ReadAsync(IdOf(mailbox), cancellationToken).ConfigureAwait(false)).Record;

    public async Task<TwoFactorRecord> UpdateAsync(string mailbox, Func<TwoFactorRecord, TwoFactorRecord> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var id = IdOf(mailbox);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (version, current) = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
            if (AfterRead is { } pause)
            {
                await pause().ConfigureAwait(false);
            }

            var primary = journal?.Primary;
            var changed = change(current);
            if (ReferenceEquals(changed, current) || changed == current)
            {
                return changed; // nothing to write (a refused code, a change that found nothing to do)
            }

            var bytes = FileTwoFactorStore.Format.Serialize(changed);
            if (bytes.Length > MaxDocumentBytes)
            {
                throw new TwoFactorUnavailableException("The document is too large.");
            }

            var narrowing = SecondFactorNarrowing.Diff(id, current, changed);
            bool written;
            try
            {
                written = await TryWriteAsync(id, version, bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (TwoFactorUnavailableException) when (journal is not null && narrowing.Narrowed.Count > 0)
            {
                // The answer was lost, the write may be made: what it takes away is journalled all the same (VIN-341).
                await journal.WrittenAsync(Kind, primary, narrowing.Narrowed).ConfigureAwait(false);
                throw;
            }

            if (written)
            {
                if (journal is not null && (narrowing.Strengthened || narrowing.Narrowed.Count > 0))
                {
                    await journal.WrittenAsync(Kind, primary, narrowing.Narrowed).ConfigureAwait(false);
                }

                return changed;
            }

            await Task.Delay(Random.Shared.Next(1, 5 + attempt), cancellationToken).ConfigureAwait(false);
        }

        throw new TwoFactorUnavailableException("The second-factor document is too busy.");
    }

    bool ISecurityReplay.Covers(string op) => op is SecurityOps.RecoveryCodeRemove or SecurityOps.PasskeyRemove or SecurityOps.TotpRemove or SecurityOps.TotpStepUsed;

    async Task<ReplayOutcome> ISecurityReplay.ReplayAsync(SecurityRecord record, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var (version, current) = await ReadAsync(record.Subject, cancellationToken).ConfigureAwait(false);
            var (changed, heldBack) = SecondFactorNarrowing.Apply(current, record);
            if (ReferenceEquals(changed, current))
            {
                return heldBack ? ReplayOutcome.HeldBack : ReplayOutcome.Unchanged;
            }

            if (await TryWriteAsync(record.Subject, version, FileTwoFactorStore.Format.Serialize(changed), cancellationToken).ConfigureAwait(false))
            {
                return ReplayOutcome.Applied;
            }

            await Task.Delay(Random.Shared.Next(1, 5 + attempt), cancellationToken).ConfigureAwait(false);
        }

        throw new TwoFactorUnavailableException("The second-factor document is too busy.");
    }

    private async Task<bool> TryWriteAsync(string id, long version, byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            return await documents.TryWriteAsync(Kind, id, version, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (SharedStateUnavailableException exception)
        {
            throw new TwoFactorUnavailableException("The second-factor store is not reachable.", exception);
        }
    }

    private async Task<(long Version, TwoFactorRecord Record)> ReadAsync(string id, CancellationToken cancellationToken)
    {
        RedisCasDocuments.Versioned stored;
        try
        {
            stored = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
        }
        catch (SharedStateUnavailableException exception)
        {
            throw new TwoFactorUnavailableException("The second-factor store is not reachable.", exception);
        }

        if (stored.Bytes is null)
        {
            return (stored.Version, TwoFactorRecord.Empty);
        }

        try
        {
            return (stored.Version, FileTwoFactorStore.Format.Deserialize(stored.Bytes) ?? throw new JsonException("The document is empty."));
        }
        catch (JsonException exception)
        {
            throw new TwoFactorUnavailableException("A second-factor document is damaged.", exception);
        }
    }
}
