using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Mail;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Scheduling;

/// <summary>
/// <see cref="IScheduledMailStore"/> on a directory (ADR-0008): <c>{id}.json</c> describes a message (and holds the encrypted mailbox password
/// while it is needed), <c>{id}.eml</c> is the mail itself. The id is random and is checked before it touches a path, so it can never lead out of
/// the directory. Every write goes to a temporary file that replaces the real one, so a crash leaves nothing half written; the changes of one
/// message are taken one at a time. Files are readable by the user of the process only (Unix).
/// </summary>
public sealed partial class FileScheduledMailStore : IScheduledMailStore
{
    /// <summary>A description larger than this was not written by this store.</summary>
    private const long MaxDescriptionBytes = 256 * 1024;

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedId();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string root;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new(StringComparer.Ordinal);

    public FileScheduledMailStore(IOptions<SchedulingOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var path = options.Value.Path;
        root = string.IsNullOrWhiteSpace(path) ? DefaultDirectory : System.IO.Path.GetFullPath(path);
    }

    /// <summary>Where the queue is when <c>Scheduling:Path</c> is not set.</summary>
    public static string DefaultDirectory => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vinette-scheduled");

    private string Description(string id) => System.IO.Path.Combine(root, id + ".json");

    private string Fence(string id, int revision) => System.IO.Path.Combine(root, id + ".rev." + revision.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private string Mail(string id) => System.IO.Path.Combine(root, id + ".eml");

    private SemaphoreSlim Lock(string id) => locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));

    public async Task AddAsync(ScheduledMail item, ReadOnlyMemory<byte> raw, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        _ = Directory.CreateDirectory(root);
        var gate = Lock(item.Id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The mail first: a description without its mail would be a message that cannot be sent.
            await WriteAtomicAsync(Mail(item.Id), raw, cancellationToken).ConfigureAwait(false);
            await WriteAtomicAsync(Description(item.Id), JsonSerializer.SerializeToUtf8Bytes(item, Json), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListAsync(string mailbox, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        var all = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(m => Same(m.Mailbox, mailbox)).OrderBy(m => m.SendAt).ThenBy(m => m.CreatedAt)];
    }

    public async Task<ScheduledMail?> GetAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        if (!Valid(id))
        {
            return null;
        }

        var item = await CurrentAsync(id, cancellationToken).ConfigureAwait(false);
        return item is not null && Same(item.Mailbox, mailbox) ? item : null;
    }

    public async Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var all = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(m => m.State == ScheduledState.Pending && m.DueAt <= now).OrderBy(m => m.DueAt)];
    }

    public async Task<IReadOnlyList<ScheduledMail>> ClaimedAsync(CancellationToken cancellationToken)
    {
        var all = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(m => m.State is ScheduledState.Sending or ScheduledState.Cancelling)];
    }

    public async Task<byte[]?> ReadRawAsync(string id, CancellationToken cancellationToken)
    {
        if (!Valid(id) || !File.Exists(Mail(id)))
        {
            return null;
        }

        try
        {
            return await File.ReadAllBytesAsync(Mail(id), cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null; // removed meanwhile
        }
    }

    /// <summary>Replaces the description whatever the revision (nobody guards it): the message must exist. Kept for callers that have no fence to hold.</summary>
    public async Task<bool> UpdateAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        return await WriteUnfencedAsync(item, expected: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> UpdateIfStateAsync(ScheduledMail item, ScheduledState expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        return await WriteUnfencedAsync(item, expected, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> WriteUnfencedAsync(ScheduledMail item, ScheduledState? expected, CancellationToken cancellationToken)
    {
        var gate = Lock(item.Id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var current = await CurrentAsync(item.Id, cancellationToken, repair: true).ConfigureAwait(false);
                if (current is null || (expected is { } state && current.State != state))
                {
                    return false;
                }

                if (await WriteCoreAsync(item with { Revision = current.Revision }, current, cancellationToken).ConfigureAwait(false) is not null)
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _ = gate.Release();
        }
    }

    public async Task<ScheduledMail?> TryWriteAsync(ScheduledMail item, ScheduledState? expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        var gate = Lock(item.Id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await CurrentAsync(item.Id, cancellationToken, repair: true).ConfigureAwait(false);
            if (current is null || current.Revision != item.Revision || (expected is { } state && current.State != state))
            {
                return null; // gone, written by someone else since it was read, or in another state
            }

            return await WriteCoreAsync(item, current, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    /// <summary>
    /// The next revision is published whole under its own name, without replacing: of two processes that both read this revision, only one can create the
    /// file (ADR-0016). The description is the highest revision; the file {id}.json is only its copy for quick reading. Called under the lock of the message.
    /// </summary>
    private async Task<ScheduledMail?> WriteCoreAsync(ScheduledMail item, ScheduledMail current, CancellationToken cancellationToken)
    {
        var next = item with { Revision = current.Revision + 1 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        var fence = Fence(item.Id, next.Revision);
        if (!await PublishAsync(fence, bytes, cancellationToken).ConfigureAwait(false)
            && !(await RemoveDeadRevisionAsync(fence, cancellationToken).ConfigureAwait(false) && await PublishAsync(fence, bytes, cancellationToken).ConfigureAwait(false)))
        {
            return null;
        }

        await WriteAtomicAsync(Description(item.Id), bytes, cancellationToken).ConfigureAwait(false);
        return next;
    }

    /// <summary>The description as it stands: the highest published revision, which is the file's own unless a writer died before it was copied.</summary>
    private async Task<ScheduledMail?> CurrentAsync(string id, CancellationToken cancellationToken, bool repair = false)
    {
        var shown = await ReadAsync(Description(id), cancellationToken).ConfigureAwait(false);
        if (shown is null)
        {
            return null; // removed (or damaged): not a message
        }

        var highest = HighestFence(id);
        if (highest <= shown.Revision)
        {
            return shown;
        }

        var published = await ReadAsync(Fence(id, highest), cancellationToken, id).ConfigureAwait(false);
        if (published is null)
        {
            return shown;
        }

        if (repair)
        {
            try
            {
                await WriteAtomicAsync(Description(id), JsonSerializer.SerializeToUtf8Bytes(published, Json), cancellationToken).ConfigureAwait(false); // finish the copy
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // the next writer does
            }
        }

        return published;
    }

    private int HighestFence(string id)
    {
        var highest = 0;
        if (!Directory.Exists(root))
        {
            return highest;
        }

        foreach (var file in Directory.EnumerateFiles(root, id + ".rev.*"))
        {
            if (int.TryParse(System.IO.Path.GetExtension(file).AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > highest)
            {
                highest = n;
            }
        }

        return highest;
    }

    /// <summary>
    /// Creates <paramref name="path"/> with <paramref name="content"/> if it does not exist; false if someone created it first. The file is created with
    /// "create new" (one winner, the operating system decides), so its content shows up while it is written: a reader that cannot parse it yet sees
    /// "being written" (<see cref="ReadAsync"/> gives null) and the revision counts as taken all the same. (A rename that must not replace is not atomic
    /// on every system, so it is not used for this.)
    /// </summary>
    private static async Task<bool> PublishAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 81920, useAsync: true);
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }

        try
        {
            await using (stream.ConfigureAwait(false))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch
        {
            TryDelete(path); // a half-written revision would block the next writer until it is found dead
            throw;
        }
    }

    /// <summary>A revision file that nobody finished writing for a minute (its writer died): it holds nothing and is removed, so that the message can go on.</summary>
    private static async Task<bool> RemoveDeadRevisionAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromMinutes(1)
            || await ReadAsync(path, cancellationToken, System.IO.Path.GetFileNameWithoutExtension(System.IO.Path.GetFileNameWithoutExtension(path))).ConfigureAwait(false) is not null)
        {
            return false;
        }

        TryDelete(path);
        return !File.Exists(path);
    }

    public async Task<bool> RemoveAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        if (!Valid(id))
        {
            return false;
        }

        var gate = Lock(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var item = await CurrentAsync(id, cancellationToken).ConfigureAwait(false);
            if (item is null || !Same(item.Mailbox, mailbox))
            {
                return false;
            }

            TryDelete(Mail(id));
            foreach (var fence in Directory.EnumerateFiles(root, id + ".rev.*"))
            {
                TryDelete(fence); // each revision is a whole description, password included
            }

            TryDelete(Description(id)); // the description last: it holds the password, and a mail without it can never be sent
            return true;
        }
        finally
        {
            _ = gate.Release();
        }
    }

    public async Task DropRawAsync(string id, CancellationToken cancellationToken)
    {
        if (!Valid(id))
        {
            return;
        }

        var gate = Lock(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryDelete(Mail(id));
        }
        finally
        {
            _ = gate.Release();
        }
    }

    private static bool Valid([NotNullWhen(true)] string? id) => WellFormedId().IsMatch(id ?? string.Empty);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void RequireId(string id)
    {
        if (!Valid(id))
        {
            throw new ArgumentException("The id of a scheduled message is 32 hexadecimal digits.", nameof(id));
        }
    }

    private async Task<List<ScheduledMail>> ReadAllAsync(CancellationToken cancellationToken)
    {
        var found = new List<ScheduledMail>();
        if (!Directory.Exists(root))
        {
            return found;
        }

        var published = new Dictionary<string, int>(StringComparer.Ordinal); // the highest revision published for each message
        foreach (var file in Directory.EnumerateFiles(root, "*.rev.*"))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(file); // {id}.rev
            if (name.EndsWith(".rev", StringComparison.Ordinal)
                && int.TryParse(System.IO.Path.GetExtension(file).AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                && published.GetValueOrDefault(name[..^4]) < n)
            {
                published[name[..^4]] = n;
            }
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            if (await ReadAsync(file, cancellationToken).ConfigureAwait(false) is not { } item)
            {
                continue;
            }

            // A writer that died before it copied its revision to the file: the published one is the description.
            found.Add(published.GetValueOrDefault(item.Id) > item.Revision && await CurrentAsync(item.Id, cancellationToken).ConfigureAwait(false) is { } newer ? newer : item);
        }

        return found;
    }

    private static async Task<ScheduledMail?> ReadAsync(string file, CancellationToken cancellationToken, string? idOfFile = null)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > MaxDescriptionBytes)
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            var item = JsonSerializer.Deserialize<ScheduledMail>(bytes, Json);
            // A file whose name and id differ was not written by this store.
            return item is not null && (idOfFile ?? System.IO.Path.GetFileNameWithoutExtension(file)) == item.Id && WellFormedId().IsMatch(item.Id) ? item : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return null; // damaged or removed meanwhile: not a message
        }
    }

    private static async Task WriteAtomicAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // the next round or the next start removes it
        }
    }
}
