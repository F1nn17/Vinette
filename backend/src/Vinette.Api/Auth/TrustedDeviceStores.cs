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

/// <summary>The same documents in Redis (<see cref="RedisCasDocuments"/>), so that every instance counts the same failures and a withdrawal holds everywhere.</summary>
public sealed class RedisTrustedDeviceStore(RedisCasDocuments documents) : ITrustedDeviceStore
{
    private const string Kind = "trusted-device";

    private const int MaxAttempts = 16;

    public async Task<IReadOnlyList<TrustedDevice>> GetAsync(string mailbox, CancellationToken cancellationToken) =>
        TrustedDeviceDocument.Parse((await documents.ReadAsync(Kind, Id(mailbox), cancellationToken).ConfigureAwait(false)).Bytes);

    public async Task UpdateAsync(string mailbox, Func<IReadOnlyList<TrustedDevice>, IReadOnlyList<TrustedDevice>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var id = Id(mailbox);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var read = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
            var current = TrustedDeviceDocument.Parse(read.Bytes);
            var changed = change(current);
            if ((current.Count == 0 && changed.Count == 0)
                || await documents.TryWriteAsync(Kind, id, read.Version, TrustedDeviceDocument.Serialize(changed), cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new SharedStateUnavailableException("The shared state keeps changing.", new TimeoutException());
    }

    private static string Id(string mailbox) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(MailboxKey.Of(mailbox))));
}
