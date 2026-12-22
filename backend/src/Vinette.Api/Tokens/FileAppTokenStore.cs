using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.Storage;
using Vinette.Core.Mail;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

/// <summary>
/// The tokens as files: one JSON document per mailbox in <c>app-tokens</c> inside the settings directory, named by the SHA-256 of the mailbox key (the first 32 hex characters
/// of that name are the mailbox part of every token of the mailbox, so that a token finds its document without a list of all mailboxes). The documents hold the encrypted password
/// of the mailbox: they are written with the same care as the settings (owner-only directory on Unix) and must be on a volume that only Vinette reads, like the Data Protection keys.
/// A document that cannot be read is an error, never an empty list: a damaged file must not make tokens vanish silently.
/// </summary>
public sealed class FileAppTokenStore : IAppTokenStore, IDisposable
{
    private const long MaxDocumentBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly FileDocumentDirectory files;

    public FileAppTokenStore(IOptions<SettingsOptions> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        files = new FileDocumentDirectory(Path.Combine(FileUserSettingsStore.ResolveDirectory(settings.Value.Path), "app-tokens"));
    }

    /// <summary>For tests only: runs between reading a document and changing it, to lay two instances' writes over each other (VIN-275, the known gap N-01 / VIN-276).</summary>
    internal Func<Task>? AfterRead { get; set; }

    /// <summary>The document of one mailbox; the Redis store keeps the same one (<see cref="Format"/> writes and reads it for both).</summary>
    internal sealed record Document(List<AppTokenRecord> Tokens);

    /// <summary>The way a token document is written and read, in files and in Redis (a version number for the day its shape changes, VIN-294).</summary>
    internal static readonly VersionedJson<Document> Format = new(Json);

    public string MailboxPart(string address) => HashOf(address)[..32];

    private static string HashOf(string address) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(MailboxKey.Of(address))));

    private static bool IsPart(string part) => part.Length == 32 && part.All(char.IsAsciiHexDigitLower);

    public async Task<IReadOnlyList<AppTokenRecord>> ListAsync(string address, CancellationToken cancellationToken)
    {
        var path = files.PathOfId(MailboxPart(address), out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await ReadAsync(path, cancellationToken).ConfigureAwait(false)).Tokens;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AppTokenRecord?> FindAsync(string mailboxPart, string id, CancellationToken cancellationToken)
    {
        if (!IsPart(mailboxPart))
        {
            return null;
        }

        var path = files.PathOfId(mailboxPart, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await ReadAsync(path, cancellationToken).ConfigureAwait(false)).Tokens.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AddTokenResult> AddAsync(AppTokenRecord token, int max, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        var result = AddTokenResult.Added;
        await ChangeAsync(
            token.Address,
            document =>
            {
                // Tokens that have run out do not count and are dropped now.
                _ = document.Tokens.RemoveAll(t => t.ExpiresAt <= now);
                if (document.Tokens.Count >= max)
                {
                    result = AddTokenResult.TooMany;
                    return document;
                }

                document.Tokens.Add(token);
                return document;
            },
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<bool> RemoveAsync(string address, string id, CancellationToken cancellationToken)
    {
        var removed = false;
        await ChangeAsync(address, document => { removed = document.Tokens.RemoveAll(t => string.Equals(t.Id, id, StringComparison.Ordinal)) > 0; return document; }, cancellationToken).ConfigureAwait(false);
        return removed;
    }

    public async Task<IReadOnlyList<string>> RemoveWhereAsync(string address, Func<AppTokenRecord, bool> pick, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pick);
        var gone = new List<string>();
        await ChangeAsync(
            address,
            document =>
            {
                foreach (var token in document.Tokens.Where(pick).ToList())
                {
                    _ = document.Tokens.Remove(token);
                    gone.Add(token.Id);
                }

                return document;
            },
            cancellationToken).ConfigureAwait(false);
        return gone;
    }

    public async Task<AppTokenRecord?> UpdateAsync(string address, string id, Func<AppTokenRecord, AppTokenRecord> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        AppTokenRecord? updated = null;
        await ChangeAsync(
            address,
            document =>
            {
                var index = document.Tokens.FindIndex(t => string.Equals(t.Id, id, StringComparison.Ordinal));
                if (index >= 0)
                {
                    updated = change(document.Tokens[index]);
                    document.Tokens[index] = updated;
                }

                return document;
            },
            cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<IReadOnlyList<AppTokenRecord>> ListWithWebhooksAsync(CancellationToken cancellationToken)
    {
        var found = new List<AppTokenRecord>();
        foreach (var file in Directory.EnumerateFiles(files.Path, "*.json"))
        {
            var part = Path.GetFileNameWithoutExtension(file);
            if (!IsPart(part))
            {
                continue;
            }

            var path = files.PathOfId(part, out var gate);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                found.AddRange((await ReadAsync(path, cancellationToken).ConfigureAwait(false)).Tokens.Where(t => t.Webhook is not null));
            }
            finally
            {
                gate.Release();
            }
        }

        return found;
    }

    public async Task<IReadOnlyList<AppTokenRecord>> RemoveExpiredAsync(DateTimeOffset expiredBefore, CancellationToken cancellationToken)
    {
        var removed = new List<AppTokenRecord>();
        foreach (var file in Directory.EnumerateFiles(files.Path, "*.json"))
        {
            var part = Path.GetFileNameWithoutExtension(file);
            if (!IsPart(part))
            {
                continue;
            }

            var path = files.PathOfId(part, out var gate);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // A document with nothing run out is left alone (not even rewritten).
                var document = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
                var gone = document.Tokens.Where(t => t.ExpiresAt <= expiredBefore).ToList();
                if (gone.Count == 0)
                {
                    continue;
                }

                _ = document.Tokens.RemoveAll(t => t.ExpiresAt <= expiredBefore);
                await PersistAsync(path, document, cancellationToken).ConfigureAwait(false);
                removed.AddRange(gone);
            }
            finally
            {
                gate.Release();
            }
        }

        return removed;
    }

    private async Task ChangeAsync(string address, Func<Document, Document> change, CancellationToken cancellationToken)
    {
        var path = files.PathOfId(MailboxPart(address), out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var read = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (AfterRead is { } pause)
            {
                await pause().ConfigureAwait(false);
            }

            await PersistAsync(path, change(read), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task PersistAsync(string path, Document changed, CancellationToken cancellationToken)
    {
        if (changed.Tokens.Count == 0)
        {
            File.Delete(path);
            return;
        }

        var bytes = Format.Serialize(changed);
        if (bytes.Length > MaxDocumentBytes)
        {
            throw new AppTokensUnavailableException("The document is too large.");
        }

        await FileDocuments.WriteAtomicAsync(path, bytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Document> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return new Document([]);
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
            throw new AppTokensUnavailableException("A token document is damaged.", exception);
        }
        catch (IOException exception)
        {
            throw new AppTokensUnavailableException("A token document could not be read.", exception);
        }
    }

    public void Dispose() => files.Dispose();
}

/// <summary>The token documents cannot be read or written (damaged, no space): nothing is changed and nothing is answered from a guess.</summary>
public sealed class AppTokensUnavailableException : Exception
{
    public AppTokensUnavailableException()
    {
    }

    public AppTokensUnavailableException(string message)
        : base(message)
    {
    }

    public AppTokensUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
