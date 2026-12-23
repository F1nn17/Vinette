using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Api.Storage;
using Vinette.Core.Mail;

namespace Vinette.Api.Auth;

/// <summary>One trusted browser of a mailbox. The token itself is not kept, only its hash.</summary>
public sealed record TrustedDevice(string Hash, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int Failures);

/// <summary>The trusted browsers of each mailbox (ADR-0039): files for one instance, Redis where the sign-in counters are shared.</summary>
public interface ITrustedDeviceStore
{
    Task<IReadOnlyList<TrustedDevice>> GetAsync(string mailbox, CancellationToken cancellationToken);

    /// <summary>Changes the list of a mailbox as one step. <paramref name="change"/> may be run more than once.</summary>
    Task UpdateAsync(string mailbox, Func<IReadOnlyList<TrustedDevice>, IReadOnlyList<TrustedDevice>> change, CancellationToken cancellationToken);
}

/// <summary>The wire form of the document, in files and in Redis. A damaged one reads as "nobody is trusted", which only takes the exemption away.</summary>
internal static class TrustedDeviceDocument
{
    private static readonly VersionedJson<Document> Format = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static byte[] Serialize(IReadOnlyList<TrustedDevice> devices) => devices.Count == 0 ? [] : Format.Serialize(new Document(devices));

    public static IReadOnlyList<TrustedDevice> Parse(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return [];
        }

        try
        {
            return Format.Deserialize(bytes)?.Devices ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed record Document(IReadOnlyList<TrustedDevice> Devices);
}

/// <summary>One JSON document per mailbox in <c>&lt;Settings:Path&gt;/devices</c>, named by the SHA-256 of the mailbox key, written atomically.</summary>
public sealed class FileTrustedDeviceStore : ITrustedDeviceStore, IDisposable
{
    private readonly FileDocumentDirectory files;

    public FileTrustedDeviceStore(IOptions<SettingsOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        files = new FileDocumentDirectory(Path.Combine(FileUserSettingsStore.ResolveDirectory(options.Value.Path), "devices"));
    }

    public async Task<IReadOnlyList<TrustedDevice>> GetAsync(string mailbox, CancellationToken cancellationToken)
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

    public async Task UpdateAsync(string mailbox, Func<IReadOnlyList<TrustedDevice>, IReadOnlyList<TrustedDevice>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var path = files.PathOfMailbox(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            var changed = change(current);
            if (current.Count == 0 && changed.Count == 0)
            {
                return; // no document is made for a mailbox that has none
            }

            await FileDocuments.WriteAtomicAsync(path, TrustedDeviceDocument.Serialize(changed), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => files.Dispose();

    private static async Task<IReadOnlyList<TrustedDevice>> ReadAsync(string path, CancellationToken cancellationToken) =>
        File.Exists(path) ? TrustedDeviceDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)) : [];
}

/// <summary>What the Redis store needs of <see cref="RedisCasDocuments"/>.</summary>
internal interface ITrustedDeviceDocuments
{
    Task<RedisCasDocuments.Versioned> ReadAsync(string id, CancellationToken cancellationToken);

    Task<bool> TryWriteAsync(string id, long expectedVersion, byte[] bytes, CancellationToken cancellationToken);
}

/// <summary>
/// The same documents in Redis (<see cref="RedisCasDocuments"/>), so that every instance counts the same failures and a withdrawal holds everywhere. A browser that stops being trusted
/// is a narrowing of access: it is journalled and waits for a replica (VIN-341, ADR-0032), so that a failover does not bring the trust back. The count of failures is not.
/// </summary>
public sealed class RedisTrustedDeviceStore : ITrustedDeviceStore, ISecurityReplay
{
    private const string Kind = "trusted-device";

    private const int MaxAttempts = 16;

    private readonly ITrustedDeviceDocuments documents;
    private readonly ISecurityJournal? journal;

    public RedisTrustedDeviceStore(RedisCasDocuments documents, ISecurityJournal? journal = null)
        : this(new Documents(documents), journal)
    {
    }

    internal RedisTrustedDeviceStore(ITrustedDeviceDocuments documents, ISecurityJournal? journal)
    {
        this.documents = documents;
        this.journal = journal;
    }

    public async Task<IReadOnlyList<TrustedDevice>> GetAsync(string mailbox, CancellationToken cancellationToken) =>
        TrustedDeviceDocument.Parse((await documents.ReadAsync(Id(mailbox), cancellationToken).ConfigureAwait(false)).Bytes);

    public async Task UpdateAsync(string mailbox, Func<IReadOnlyList<TrustedDevice>, IReadOnlyList<TrustedDevice>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        _ = await ChangeAsync(Id(mailbox), change, journal, cancellationToken).ConfigureAwait(false);
    }

    bool ISecurityReplay.Covers(string op) => op == SecurityOps.TrustedDeviceRemove;

    async Task<ReplayOutcome> ISecurityReplay.ReplayAsync(SecurityRecord record, CancellationToken cancellationToken)
    {
        // The journal is a file: what it names is used as part of a key only if it looks like one of ours.
        if (record.Subject.Length != 64 || !record.Subject.All(char.IsAsciiHexDigitLower))
        {
            return ReplayOutcome.Unchanged;
        }

        var removed = await ChangeAsync(record.Subject, current => [.. current.Where(d => d.Hash != record.Value)], null, cancellationToken).ConfigureAwait(false);
        return removed ? ReplayOutcome.Applied : ReplayOutcome.Unchanged;
    }

    // True when something was written.
    private async Task<bool> ChangeAsync(string id, Func<IReadOnlyList<TrustedDevice>, IReadOnlyList<TrustedDevice>> change, ISecurityJournal? into, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var read = await documents.ReadAsync(id, cancellationToken).ConfigureAwait(false);
            var current = TrustedDeviceDocument.Parse(read.Bytes);
            var changed = change(current);
            if (changed.SequenceEqual(current))
            {
                return false;
            }

            SecurityRecord[] narrowed = [.. current
                .Where(d => changed.All(c => c.Hash != d.Hash))
                .Select(d => new SecurityRecord(SecurityOps.TrustedDeviceRemove, id, d.Hash))];
            var primary = into?.Primary;
            bool written;
            try
            {
                written = await documents.TryWriteAsync(id, read.Version, TrustedDeviceDocument.Serialize(changed), cancellationToken).ConfigureAwait(false);
            }
            catch (SharedStateUnavailableException) when (into is not null && narrowed.Length > 0)
            {
                // The answer was lost, the write may be made: the withdrawal is journalled all the same (VIN-341).
                await into.WrittenAsync(Kind, primary, narrowed).ConfigureAwait(false);
                throw;
            }

            if (written)
            {
                if (into is not null && narrowed.Length > 0)
                {
                    await into.WrittenAsync(Kind, primary, narrowed).ConfigureAwait(false);
                }

                return true;
            }
        }

        throw new SharedStateUnavailableException("The shared state keeps changing.", new TimeoutException());
    }

    private static string Id(string mailbox) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(MailboxKey.Of(mailbox))));

    private sealed class Documents(RedisCasDocuments documents) : ITrustedDeviceDocuments
    {
        public Task<RedisCasDocuments.Versioned> ReadAsync(string id, CancellationToken cancellationToken) => documents.ReadAsync(Kind, id, cancellationToken);

        public Task<bool> TryWriteAsync(string id, long expectedVersion, byte[] bytes, CancellationToken cancellationToken) =>
            documents.TryWriteAsync(Kind, id, expectedVersion, bytes, cancellationToken);
    }
}
