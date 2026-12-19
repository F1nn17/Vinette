using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Settings;

/// <summary>
/// The times of postponed messages and reminders as files (VNT-23): one JSON document per mailbox in <c>&lt;Settings:Path&gt;/snooze</c>, named by the SHA-256
/// of the lower-cased address, written atomically and changed under the same locks as the settings (one at a time per mailbox in the process, and across
/// instances with the shared lock). Apart from the settings so that their size limit is not shared with the signatures and the templates. The times that version
/// VNT-22 kept in the settings are moved here the first time a mailbox is used.
/// </summary>
public sealed partial class FileSnoozeStore : ISnoozeStore, IDisposable
{
    private const int LockStripes = 64;

    /// <summary>Far more than <see cref="SnoozeNames.MaxEntries"/> times of the longest Message-ID and folder name take.</summary>
    private const long DefaultMaxDocumentBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string directory;
    private readonly IUserSettingsStore settings;
    private readonly ILogger<FileSnoozeStore> logger;
    private readonly SharedState.IDistributedLock sharedLock;
    private readonly SemaphoreSlim[] locks = [.. Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> moved = new(StringComparer.Ordinal);

    /// <summary>The size above which a document is neither read nor written; settable for tests.</summary>
    internal long MaxDocumentBytes { get; init; } = DefaultMaxDocumentBytes;

    public FileSnoozeStore(IOptions<SettingsOptions> options, IUserSettingsStore settings, ILogger<FileSnoozeStore> logger, SharedState.IDistributedLock? sharedLock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.settings = settings;
        this.logger = logger;
        this.sharedLock = sharedLock ?? new SharedState.NoDistributedLock();
        directory = System.IO.Path.Combine(FileUserSettingsStore.ResolveDirectory(options.Value.Path), "snooze");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public async Task<IReadOnlyList<SnoozeEntry>> GetAsync(string mailbox, CancellationToken cancellationToken)
    {
        await MoveFromSettingsAsync(mailbox, cancellationToken).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<SnoozeEntry>> UpdateAsync(string mailbox, Func<IReadOnlyList<SnoozeEntry>, IReadOnlyList<SnoozeEntry>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await MoveFromSettingsAsync(mailbox, cancellationToken).ConfigureAwait(false);
        return await ChangeAsync(mailbox, change, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SnoozeEntry>> ChangeAsync(string mailbox, Func<IReadOnlyList<SnoozeEntry>, IReadOnlyList<SnoozeEntry>> change, CancellationToken cancellationToken)
    {
        var path = PathOf(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var shared = await sharedLock.AcquireAsync("snooze:" + mailbox.Trim(), cancellationToken).ConfigureAwait(false);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = await ReadRawAsync(path, cancellationToken).ConfigureAwait(false);
                var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
                var changed = change(current);
                if (changed.Count > SnoozeNames.MaxEntries)
                {
                    throw new TooManySnoozesException();
                }

                var document = JsonSerializer.SerializeToUtf8Bytes(new Document(changed), Json);
                if (document.Length > MaxDocumentBytes)
                {
                    throw new TooManySnoozesException(); // the lawful limits of one time make this unreachable for MaxEntries times; if it is reached, nothing more is kept
                }

                await shared.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
                if (!(await ReadRawAsync(path, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(before))
                {
                    continue; // someone wrote while this holder stood still: the change is made again on what they wrote
                }

                await FileUserSettingsStore.WriteAsync(path, document, cancellationToken).ConfigureAwait(false);
                return changed;
            }

            throw new SharedState.SharedStateUnavailableException("The times of postponed messages kept changing while they were being changed.");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The times that version VNT-22 kept in the settings go into this document (the ones already here win), and then leave the settings. Once per mailbox and process.</summary>
    private async Task MoveFromSettingsAsync(string mailbox, CancellationToken cancellationToken)
    {
        var key = Vinette.Core.Mail.MailboxKey.Of(mailbox);
        if (moved.ContainsKey(key))
        {
            return;
        }

        var old = (await settings.GetAsync(mailbox, cancellationToken).ConfigureAwait(false)).Snoozes;
        if (old.Count > 0)
        {
            // Written here first, then taken out of the settings: a stop in between leaves the times in both places, and the next start merges them again.
            await ChangeAsync(
                mailbox,
                current => [.. current, .. old.Where(o => !current.Any(c => c.Kind == o.Kind && c.Folder == o.Folder && c.MessageId == o.MessageId))],
                cancellationToken).ConfigureAwait(false);
            await settings.UpdateAsync(mailbox, s => s with { Snoozes = [] }, cancellationToken).ConfigureAwait(false);
            LogMoved(old.Count);
        }

        moved[key] = true;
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

    private static async Task<byte[]> ReadRawAsync(string path, CancellationToken cancellationToken)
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

    private async Task<IReadOnlyList<SnoozeEntry>> ReadAsync(string path, CancellationToken cancellationToken)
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
            if (document?.Entries is not { } entries || entries.Count > SnoozeNames.MaxEntries
                || entries.Any(e => !Enum.IsDefined(e.Kind) || !SnoozeNames.CanKeepUnder(e.MessageId) || e.Folder is not { Length: > 0 and <= 255 } || e.Folder.Any(char.IsControl)))
            {
                throw new JsonException("The document is not valid.");
            }

            return entries;
        }
        catch (JsonException)
        {
            // Not what this store wrote: kept aside for the administrator. The times are lost; a message that waits without a time comes back at the next check.
            try
            {
                File.Move(path, $"{path}.damaged", overwrite: true);
            }
            catch (IOException)
            {
                // It stays where it is and is replaced by the next change.
            }

            LogDamaged();
            return [];
        }
    }

    private sealed record Document(IReadOnlyList<SnoozeEntry> Entries);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A file with the times of postponed messages could not be read and was set aside; those messages come back at the next check")]
    private partial void LogDamaged();

    [LoggerMessage(Level = LogLevel.Information, Message = "Moved {Count} times of postponed messages from the settings to their own document")]
    private partial void LogMoved(int count);
}
