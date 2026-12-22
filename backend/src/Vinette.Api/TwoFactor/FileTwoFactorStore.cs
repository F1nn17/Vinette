using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.Storage;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>
/// The second-factor documents as files: one JSON document per mailbox in <c>two-factor</c> inside the settings directory, named by the SHA-256 of the
/// mailbox key. A document that cannot be read is an error (<see cref="TwoFactorUnavailableException"/>), never an empty one: the second step must not turn
/// itself off because a file was damaged.
/// </summary>
public sealed class FileTwoFactorStore : ITwoFactorStore, IDisposable
{
    private const long MaxDocumentBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The way a second-factor document is written and read, in files and in Redis (a version number for the day its shape changes, VIN-294).</summary>
    /// <remarks>
    /// Version 2 (VIN-309) keeps the recovery codes as hashes in <c>recoveryCodeHashes</c>. The step from 1 to 2 changes nothing in the JSON (a version 1 document has the encrypted codes in the old property,
    /// and the service turns them into hashes at the first code used or the next set); the number is raised so that an earlier version of Vinette, which would read such a document as one without recovery
    /// codes, refuses it instead (docs/upgrade.md: to go back, restore the documents from before the update).
    /// </remarks>
    internal static readonly VersionedJson<TwoFactorRecord> Format = new(Json, [document => document]);

    private readonly FileDocumentDirectory files;
    private readonly SharedState.IDistributedLock sharedLock;

    public FileTwoFactorStore(IOptions<SettingsOptions> settings, SharedState.IDistributedLock? sharedLock = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        this.sharedLock = sharedLock ?? new SharedState.NoDistributedLock();
        files = new FileDocumentDirectory(System.IO.Path.Combine(FileUserSettingsStore.ResolveDirectory(settings.Value.Path), "two-factor"));
    }

    public async Task<TwoFactorRecord> GetAsync(string mailbox, CancellationToken cancellationToken)
    {
        var path = files.PathOfMailbox(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync(path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<TwoFactorRecord> UpdateAsync(string mailbox, Func<TwoFactorRecord, TwoFactorRecord> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var path = files.PathOfMailbox(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var shared = await sharedLock.AcquireAsync("two-factor:" + Vinette.Core.Mail.MailboxKey.Of(mailbox), cancellationToken).ConfigureAwait(false);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            var changed = change(current);
            var document = Format.Serialize(changed);
            if (document.Length > MaxDocumentBytes)
            {
                throw new TwoFactorUnavailableException("The document is too large.");
            }

            await shared.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
            await FileDocuments.WriteAtomicAsync(path, document, cancellationToken).ConfigureAwait(false);
            return changed;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => files.Dispose();

    private static async Task<TwoFactorRecord> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return TwoFactorRecord.Empty;
        }

        try
        {
            if (info.Length > MaxDocumentBytes)
            {
                throw new JsonException("The document is too large.");
            }

            await using var stream = File.OpenRead(path);
            return await Format.DeserializeAsync(stream, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("The document is empty.");
        }
        catch (JsonException exception)
        {
            // Neither the name nor the content goes into the message: only that this document cannot be trusted.
            throw new TwoFactorUnavailableException("A second-factor document is damaged.", exception);
        }
        catch (IOException exception)
        {
            throw new TwoFactorUnavailableException("A second-factor document could not be read.", exception);
        }
    }
}
