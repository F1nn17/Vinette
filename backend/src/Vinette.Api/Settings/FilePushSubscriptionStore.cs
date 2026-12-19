using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Push;
using Vinette.Core.Mail;

namespace Vinette.Api.Settings;

/// <summary>
/// The push subscriptions as files (VIN-250): one JSON document per mailbox in <c>&lt;Settings:Path&gt;/push</c>, named by the SHA-256 of the lower-cased address,
/// written atomically, changed under the same locks as the other per-mailbox documents (one at a time in the process, and across instances with the shared lock).
/// The endpoints in it are capability URLs: the directory is for the service user only (on Unix mode 0700) and nothing here is logged.
/// </summary>
public sealed partial class FilePushSubscriptionStore : IPushSubscriptionStore, IDisposable
{
    private const int LockStripes = 64;
    private const long MaxDocumentBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private readonly string directory;
    private readonly ILogger<FilePushSubscriptionStore> logger;
    private readonly SharedState.IDistributedLock sharedLock;
    private readonly SemaphoreSlim[] locks = [.. Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1))];

    public FilePushSubscriptionStore(IOptions<SettingsOptions> options, ILogger<FilePushSubscriptionStore> logger, SharedState.IDistributedLock? sharedLock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.logger = logger;
        this.sharedLock = sharedLock ?? new SharedState.NoDistributedLock();
        directory = System.IO.Path.Combine(FileUserSettingsStore.ResolveDirectory(options.Value.Path), "push");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async Task<IReadOnlyList<PushSubscriptionEntry>> GetAsync(string mailbox, CancellationToken cancellationToken)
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

    public async Task<IReadOnlyList<PushSubscriptionEntry>> UpdateAsync(string mailbox, Func<IReadOnlyList<PushSubscriptionEntry>, IReadOnlyList<PushSubscriptionEntry>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var path = PathOf(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var shared = await sharedLock.AcquireAsync("push:" + mailbox.Trim(), cancellationToken).ConfigureAwait(false);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            var changed = change(current);
            var document = JsonSerializer.SerializeToUtf8Bytes(new Document(changed), Json);
            if (document.Length > MaxDocumentBytes)
            {
                throw new InvalidOperationException("The subscriptions are too large.");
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
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(MailboxKey.Of(mailbox)));
        gate = locks[hash[0] % LockStripes];
        return System.IO.Path.Combine(directory, Convert.ToHexStringLower(hash) + ".json");
    }

    private async Task<IReadOnlyList<PushSubscriptionEntry>> ReadAsync(string path, CancellationToken cancellationToken)
    {
        FileInfo info = new(path);
        if (!info.Exists)
        {
            return [];
        }

        try
        {
            if (info.Length > MaxDocumentBytes)
            {
                throw new JsonException("The document is too large.");
            }

            await using var stream = File.OpenRead(path);
            var document = await JsonSerializer.DeserializeAsync<Document>(stream, Json, cancellationToken).ConfigureAwait(false);
            if (document?.Entries is not { Count: <= 100 } entries
                || entries.Any(e => e is null || !PushEndpointPolicy.IsAllowed(e.Endpoint, out _) || string.IsNullOrEmpty(e.Id)))
            {
                throw new JsonException("The document is not valid.");
            }

            return entries;
        }
        catch (JsonException)
        {
            try
            {
                File.Move(path, $"{path}.damaged", overwrite: true);
            }
            catch (IOException)
            {
                // it stays where it is and is replaced by the next change
            }

            LogDamaged();
            return [];
        }
    }

    private sealed record Document(IReadOnlyList<PushSubscriptionEntry> Entries);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A file with push subscriptions could not be read and was set aside; the devices have to subscribe again")]
    private partial void LogDamaged();
}
