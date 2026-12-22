using System.Security.Cryptography;
using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Api.Storage;

/// <summary>
/// What the file stores of per-mailbox documents have in common (VIN-294): a directory only the service may use, the name of a document from the mailbox (a SHA-256 of the lower-cased address, so the
/// listing does not show who the users are), the stripes of locks that serialise the changes of one document, and the three things done to a file the same way everywhere — read it (capped), write it
/// so that a crash never leaves half of it, and set a damaged one aside.
/// </summary>
internal sealed class FileDocumentDirectory : IDisposable
{
    private const int LockStripes = 64;

    private readonly SemaphoreSlim[] locks = [.. Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>Makes the directory (owner-only on Unix) if it is not there.</summary>
    public FileDocumentDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
        _ = Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public string Path { get; }

    /// <summary>The file of the mailbox (<c>{sha256}.json</c>) and the lock that guards it.</summary>
    public string PathOfMailbox(string mailbox, out SemaphoreSlim gate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailbox);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(MailboxKey.Of(mailbox)));
        gate = locks[hash[0] % LockStripes];
        return System.IO.Path.Combine(Path, Convert.ToHexStringLower(hash) + ".json");
    }

    /// <summary>The file named by <paramref name="id"/> (a lower-case hex name whose first byte picks the lock) and the lock that guards it.</summary>
    public string PathOfId(string id, out SemaphoreSlim gate)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        gate = locks[Convert.ToInt32(id[..2], 16) % LockStripes];
        return System.IO.Path.Combine(Path, id + ".json");
    }

    public void Dispose()
    {
        foreach (var gate in locks)
        {
            gate.Dispose();
        }
    }
}

internal static class FileDocuments
{
    /// <summary>The bytes of the file, or none when it is not there.</summary>
    public static async Task<byte[]> ReadRawAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    /// <summary>
    /// Writes <paramref name="document"/> to a temporary file in the same directory (flushed to disk) and moves it over <paramref name="path"/>, so a crash leaves either the old document or the new one,
    /// never half of one. Owner-only on Unix.
    /// </summary>
    public static async Task WriteAtomicAsync(string path, byte[] document, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(document, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>
    /// Sets a document that cannot be read aside as <c>{path}.damaged</c> for the administrator (one copy, replaced by a newer one, so a document that keeps being damaged cannot fill the disk).
    /// If it cannot be moved it stays where it is and the next save replaces it. Neither the name nor the content is logged by this.
    /// </summary>
    public static void SetAside(string path)
    {
        try
        {
            File.Move(path, $"{path}.damaged", overwrite: true);
        }
        catch (IOException)
        {
            // It stays where it is and is replaced by the next save.
        }
    }
}
