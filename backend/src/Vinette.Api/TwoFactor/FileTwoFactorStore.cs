using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>
/// The second-factor documents as files: one JSON document per mailbox in <c>two-factor</c> inside the settings directory, named by the SHA-256 of the
/// mailbox key. A document that cannot be read is an error (<see cref="TwoFactorUnavailableException"/>), never an empty one: the second step must not turn
/// itself off because a file was damaged.
/// </summary>
public sealed class FileTwoFactorStore : ITwoFactorStore, IDisposable
{
    private const int LockStripes = 64;
    private const long MaxDocumentBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string directory;
    private readonly SharedState.IDistributedLock sharedLock;
    private readonly SemaphoreSlim[] locks = [.. Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1))];

    public FileTwoFactorStore(IOptions<SettingsOptions> settings, SharedState.IDistributedLock? sharedLock = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        this.sharedLock = sharedLock ?? new SharedState.NoDistributedLock();
        directory = System.IO.Path.Combine(FileUserSettingsStore.ResolveDirectory(settings.Value.Path), "two-factor");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async Task<TwoFactorRecord> GetAsync(string mailbox, CancellationToken cancellationToken)
    {
        var path = PathOf(mailbox, out var gate);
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
        var path = PathOf(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var shared = await sharedLock.AcquireAsync("two-factor:" + Vinette.Core.Mail.MailboxKey.Of(mailbox), cancellationToken).ConfigureAwait(false);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            var changed = change(current);
            var document = JsonSerializer.SerializeToUtf8Bytes(changed, Json);
            if (document.Length > MaxDocumentBytes)
            {
                throw new TwoFactorUnavailableException("The document is too large.");
            }

            await shared.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
            await FileUserSettingsStore.WriteAsync(path, document, cancellationToken).ConfigureAwait(false);
            return changed;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        foreach (var gate in locks)
        {
            gate.Dispose();
        }
    }

    private string PathOf(string mailbox, out SemaphoreSlim gate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mailbox);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Vinette.Core.Mail.MailboxKey.Of(mailbox)));
        gate = locks[hash[0] % LockStripes];
        return System.IO.Path.Combine(directory, Convert.ToHexStringLower(hash) + ".json");
    }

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
            return await JsonSerializer.DeserializeAsync<TwoFactorRecord>(stream, Json, cancellationToken).ConfigureAwait(false)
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
