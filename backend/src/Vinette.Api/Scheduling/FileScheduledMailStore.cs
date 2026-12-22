using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Storage;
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

    /// <summary>The way a scheduled message is written and read, in files and in Redis (a version number for the day its shape changes, VIN-294).</summary>
    internal static readonly VersionedJson<ScheduledMail> Format = new(Json);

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

    /// <summary>The mark that a message was removed (ADR-0018): without it a slow reader that finishes the copy of a revision after the removal would bring the message back.</summary>
    private string Gone(string id) => System.IO.Path.Combine(root, id + ".gone");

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
            await WriteAtomicAsync(Description(item.Id), Format.Serialize(item), cancellationToken).ConfigureAwait(false);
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
    /// file (ADR-0016). A name is never deleted and never used twice (ADR-0018): a revision that its writer did not finish is skipped, not cleared, so a
    /// writer that stalled and wakes up cannot find its file replaced by another's and believe it is its own. After it has written, the writer looks again:
    /// if a higher revision exists and its own place stood unfinished for so long that others skip it (DeadAfter), it lost, and it reports so; a writer that finished
    /// in time cannot have been skipped, so a higher revision is one built on it and its write stands. The description is the highest valid revision; {id}.json is only its copy for quick reading.
    /// Called under the lock of the message.
    /// </summary>
    private async Task<ScheduledMail?> WriteCoreAsync(ScheduledMail item, ScheduledMail current, CancellationToken cancellationToken)
    {
        var above = Fences(item.Id).Where(f => f.Number > current.Revision).ToList();
        if (above.Any(f => DateTime.UtcNow - File.GetLastWriteTimeUtc(f.Path) < DeadAfter))
        {
            return null; // a writer is in the middle of one: its place is taken
        }

        // Places above the current revision that nobody finished (their writers are dead or stalled for long) are skipped over, not reused.
        var next = item with { Revision = Math.Max(above.Count == 0 ? 0 : above.Max(f => f.Number), current.Revision) + 1 };
        var bytes = Format.Serialize(next);
        var fence = Fence(item.Id, next.Revision);
        var startedAt = Clock();
        if (!await PublishAsync(fence, bytes, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // Another writer skips a place only after it has stood unfinished for DeadAfter. A writer that finished its place sooner than that cannot have
        // been passed: a higher place beside it is a writer that built on it (it read this revision as the current one), and this write stands.
        var stalled = Clock() - startedAt >= DeadAfter;

        // Written, and now a second look: a higher place means that another writer passed this one while it stalled (it skipped this place as unfinished);
        // a valid revision below this one that was not there to begin with means that this one skipped a place whose writer was only slow. Either way
        // this writer lost. The safe direction: what it meant to do is not done, and an interrupted step is set right by the recovery of the queue.
        if (AfterPublish is { } between2)
        {
            await between2().ConfigureAwait(false); // tests only: another writer gets in right after this one has published
        }

        var after = Fences(item.Id);
        var passed = after.Any(f => f.Number > next.Revision);
        if (passed && stalled)
        {
            TryDelete(fence); // lost: it must not stand as a valid revision that the writer was told is not there
            return null;
        }

        foreach (var between in after.Where(f => f.Number > current.Revision && f.Number < next.Revision))
        {
            if (await ReadAsync(between.Path, cancellationToken, item.Id).ConfigureAwait(false) is { } filled && filled.Revision == between.Number)
            {
                TryDelete(fence); // retracted: the slower writer's revision stands
                return null;
            }
        }

        if (File.Exists(Gone(item.Id)))
        {
            TryDelete(fence);
            return null; // removed while this writer was at work: it stays removed
        }

        if (passed)
        {
            return next; // a later writer owns the quick-reading copy; this revision is in its base
        }

        try
        {
            await WriteAtomicAsync(Description(item.Id), bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The revision is published: it is the description. Only the quick-reading copy is late (a reader holds the file); the next look or writer finishes it.
        }

        return next;
    }

    /// <summary>The time of the writers' own measurements (how long a place stood unfinished); tests move it.</summary>
    internal Func<DateTime> Clock { get; set; } = static () => DateTime.UtcNow;

    /// <summary>Tests only: runs after a revision has been published, before its writer looks again.</summary>
    internal Func<Task>? AfterPublish { get; set; }

    /// <summary>Tests only: runs while a revision file exists but is still empty.</summary>
    internal Func<Task>? WhileFileIsEmpty { get; set; }

    /// <summary>A revision that has not been finished for this long was left by a writer that is not coming back (or is stalled so long that it is treated as lost).</summary>
    private static readonly TimeSpan DeadAfter = TimeSpan.FromMinutes(1);

    /// <summary>The description as it stands: the highest valid revision, which is the file's own unless a writer died before it was copied.</summary>
    private async Task<ScheduledMail?> CurrentAsync(string id, CancellationToken cancellationToken, bool repair = false)
    {
        var shown = File.Exists(Gone(id)) ? null : await ReadAsync(Description(id), cancellationToken).ConfigureAwait(false);
        if (shown is null)
        {
            return null; // removed (or damaged): not a message
        }

        ScheduledMail? published = null;
        foreach (var (number, path) in Fences(id).Where(f => f.Number > shown.Revision).OrderByDescending(f => f.Number))
        {
            if (await ReadAsync(path, cancellationToken, id).ConfigureAwait(false) is { } valid && valid.Revision == number)
            {
                published = valid; // places that were skipped (unfinished) are passed over
                break;
            }
        }

        if (published is null)
        {
            return shown;
        }

        if (repair && !File.Exists(Gone(id)))
        {
            try
            {
                await WriteAtomicAsync(Description(id), Format.Serialize(published), cancellationToken).ConfigureAwait(false); // finish the copy
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // the next writer does
            }
        }

        return published;
    }

    /// <summary>The published revisions of a message, valid or not, by number.</summary>
    private List<(int Number, string Path)> Fences(string id)
    {
        var found = new List<(int, string)>();
        if (!Directory.Exists(root))
        {
            return found;
        }

        foreach (var file in Directory.EnumerateFiles(root, id + ".rev.*"))
        {
            if (int.TryParse(System.IO.Path.GetExtension(file).AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            {
                found.Add((n, file));
            }
        }

        return found;
    }

    /// <summary>
    /// Creates <paramref name="path"/> with <paramref name="content"/> if it does not exist; false if someone created it first. The file is created with
    /// "create new" (one winner, the operating system decides), so its content shows up while it is written: a reader that cannot parse it yet sees
    /// "being written" (<see cref="ReadAsync"/> gives null) and the revision counts as taken all the same. (A rename that must not replace is not atomic
    /// on every system, so it is not used for this.)
    /// </summary>
    private async Task<bool> PublishAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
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

                if (WhileFileIsEmpty is { } stall)
                {
                    await stall().ConfigureAwait(false); // tests only: the writer stands still between creating the file and filling it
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

            // The mark first, so that nothing that is half-way through (the copy of a revision, a write by a holder that stalled) can bring it back.
            await WriteAtomicAsync(Gone(id), "gone"u8.ToArray(), cancellationToken).ConfigureAwait(false);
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

    private static bool Same(string a, string b) => Vinette.Core.Mail.MailboxKey.Same(a, b);

    private static void RequireId(string id)
    {
        if (!Valid(id))
        {
            throw new ArgumentException("The id of a scheduled message is 32 hexadecimal digits.", nameof(id));
        }
    }

    /// <summary>Every message of every mailbox (the move into Redis and back, VIN-285).</summary>
    internal async Task<IReadOnlyList<ScheduledMail>> AllAsync(CancellationToken cancellationToken) => await ReadAllAsync(cancellationToken).ConfigureAwait(false);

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

        // A removal mark has done its work when nothing of the message can be late any more; the ids are random, so the mark is never needed again.
        foreach (var mark in Directory.EnumerateFiles(root, "*.gone"))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(mark) > TimeSpan.FromDays(7))
            {
                TryDelete(mark);
            }
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            if (await ReadAsync(file, cancellationToken).ConfigureAwait(false) is not { } item || File.Exists(Gone(item.Id)))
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
        // A file that is being replaced can be refused to a reader for a moment on some systems (Windows): asked again a few times, not taken for "gone".
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > MaxDescriptionBytes)
                {
                    return null;
                }

                var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
                var item = Format.Deserialize(bytes);
                // A file whose name and id differ was not written by this store.
                return item is not null && (idOfFile ?? System.IO.Path.GetFileNameWithoutExtension(file)) == item.Id && WellFormedId().IsMatch(item.Id) ? item : null;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException or UnsupportedDocumentVersionException)
            {
                return null; // removed meanwhile, damaged, or written by a newer version (left where it is): not a message for this one
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 20)
                {
                    return null;
                }

                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }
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
