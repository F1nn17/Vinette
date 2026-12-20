using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using Vinette.Api.Configuration;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>What an import has done so far; it is kept while the import runs so that a stop (time, size) or a failure still reports what was done.</summary>
internal sealed class ImportProgress
{
    /// <summary>Mails in the file seen so far (put in, left out or not readable).</summary>
    public int Total { get; set; }

    public int Imported { get; set; }

    public int Skipped { get; set; }

    public int Failed { get; set; }

    /// <summary>Of the skipped mails, how many were in the folder already (a repeated import).</summary>
    public int Duplicates { get; set; }

    /// <summary>Why the import ended before the end of the file: <see cref="ImportStops"/>; null when it read it all.</summary>
    public string? Stopped { get; set; }
}

/// <summary>The reasons an import ends before the end of the file (the <c>stopped</c> of the result).</summary>
public static class ImportStops
{
    /// <summary><c>Transfer:TransferTimeoutMinutes</c> ran out.</summary>
    public const string Timeout = "timeout";

    /// <summary>The zip unpacks to more than <c>Transfer:MaxUnpackedBytes</c>.</summary>
    public const string UnpackedLimit = "unpacked_limit";

    /// <summary>The rest of the file could not be read (it is damaged).</summary>
    public const string Unreadable = "unreadable";
}

/// <summary>One mail waiting to be put into the folder.</summary>
internal readonly record struct ImportItem(byte[] Content, DateTimeOffset Date, bool Seen);

internal enum ImportKind
{
    Unknown,
    Mbox,
    Zip,
    Eml,
}

/// <summary>
/// Reads an uploaded file mail by mail and hands the mails to the mail server in batches that are bounded by bytes as well as by count (VIN-277). At any moment it holds
/// the batch that is waiting (at most <c>Transfer:BatchBytes</c>, a single bigger mail goes alone) and the one mail it is reading; a zip entry is read into an array of the size it
/// says, and every byte really read is counted against <c>Transfer:MaxUnpackedBytes</c>, whatever the zip claims. The mails already in the folder (by Message-ID) are not put in again.
/// </summary>
internal static class ImportEngine
{
    /// <summary>The most mails in one batch, however small.</summary>
    public const int MaxBatchMessages = 25;

    private const int ReadChunk = 81920;

    private sealed record Incoming(byte[] Content, DateTimeOffset? Date, bool Seen, bool TooLarge, bool Unreadable = false);

    public static ImportKind Detect(Stream file)
    {
        var head = new byte[512];
        var read = file.Read(head, 0, head.Length);
        file.Position = 0;
        if (read >= 4 && head[0] == 'P' && head[1] == 'K' && head[2] == 3 && head[3] == 4)
        {
            return ImportKind.Zip;
        }

        var text = System.Text.Encoding.Latin1.GetString(head, 0, read).TrimStart('\r', '\n', ' ');
        if (text.StartsWith("From ", StringComparison.Ordinal))
        {
            return ImportKind.Mbox;
        }

        // A single mail: header lines ("Name: value") first. Binary files, scripts and pages do not look like that.
        var first = text.Split('\n').FirstOrDefault()?.TrimEnd('\r') ?? string.Empty;
        var colon = first.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && first[..colon].All(c => c is > ' ' and < (char)127 and not ':') && read > 0 ? ImportKind.Eml : ImportKind.Unknown;
    }

    /// <summary>The Message-ID the way it is compared: no spaces, no angle brackets.</summary>
    public static string? NormalizeId(string? id)
    {
        var text = id?.Trim().Trim('<', '>').Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>
    /// Runs the import. <paramref name="append"/> puts a batch into the folder and says how many went in and how many the server refused. A client that goes away
    /// (<paramref name="cancellationToken"/>) ends it with <see cref="OperationCanceledException"/>; <paramref name="stopToken"/> (the time limit) ends it quietly with
    /// <see cref="ImportStops.Timeout"/>; either way <paramref name="progress"/> says what was done. A batch that has been handed to the mail server is finished
    /// (only the client going away interrupts it), so that the counts are true.
    /// </summary>
    /// <exception cref="FormatException">Nothing in the file could be read as mail.</exception>
    /// <exception cref="InvalidDataException">The zip is damaged or has too many files.</exception>
    public static async Task RunAsync(
        Stream file,
        ImportKind kind,
        TransferOptions limits,
        IMessageParser parser,
        IReadOnlySet<string>? existing,
        Func<IReadOnlyList<ImportItem>, CancellationToken, Task<(int Done, int Failed)>> append,
        ImportProgress progress,
        CancellationToken stopToken,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopToken, cancellationToken);
        var token = linked.Token;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<ImportItem>();
        long pendingBytes = 0;

        async Task FlushAsync()
        {
            if (pending.Count == 0)
            {
                return;
            }

            var batch = pending.ToArray();
            pending.Clear();
            pendingBytes = 0;
            var outcome = await append(batch, cancellationToken);
            progress.Imported += outcome.Done;
            progress.Failed += outcome.Failed;
        }

        try
        {
            await foreach (var incoming in ReadAsync(file, kind, limits, () => progress.Total >= limits.MaxImportMessages, token))
            {
                progress.Total++;
                if (progress.Total > limits.MaxImportMessages || incoming.TooLarge)
                {
                    progress.Skipped++;
                    continue;
                }

                if (incoming.Unreadable)
                {
                    progress.Failed++;
                    continue;
                }

                var headers = await ReadHeadersAsync(parser, incoming.Content, token);
                if (headers is null)
                {
                    progress.Failed++;
                    continue;
                }

                if (NormalizeId(headers.MessageId) is { } id)
                {
                    // The same mail twice in one file (same Message-ID) is put in once; so is one the folder has (an import repeated).
                    if (!seenIds.Add(id))
                    {
                        progress.Skipped++;
                        continue;
                    }

                    if (existing is not null && existing.Contains(id))
                    {
                        progress.Skipped++;
                        progress.Duplicates++;
                        continue;
                    }
                }

                var size = incoming.Content.Length;
                if (pending.Count > 0 && (pending.Count >= MaxBatchMessages || pendingBytes + size > limits.BatchBytes))
                {
                    await FlushAsync();
                }

                pending.Add(new ImportItem(incoming.Content, incoming.Date ?? headers.Date ?? DateTimeOffset.UtcNow, incoming.Seen));
                pendingBytes += size;
                if (pending.Count >= MaxBatchMessages || pendingBytes >= limits.BatchBytes)
                {
                    await FlushAsync();
                }
            }

            await FlushAsync();
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            progress.Stopped ??= ImportStops.Timeout;
        }
        catch (UnpackedLimitException)
        {
            progress.Stopped = ImportStops.UnpackedLimit;
        }
        catch (Exception exception) when (exception is FormatException or InvalidDataException && progress.Total > 0)
        {
            // Part of the file was good and is in: say so instead of throwing it away behind an error.
            progress.Stopped = ImportStops.Unreadable;
        }

        // The batch that was waiting when the import stopped goes in as well: it is read and checked, only the rest is not.
        if (pending.Count > 0 && progress.Stopped is not null)
        {
            await FlushAsync();
        }
    }

    private sealed class UnpackedLimitException : Exception;

    private sealed record MailHead(string? MessageId, DateTimeOffset? Date);

    /// <summary>The Message-ID and the date of a mail; null when it has no header lines at all (it is not a mail).</summary>
    private static async Task<MailHead?> ReadHeadersAsync(IMessageParser parser, byte[] content, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(content, writable: false);
        var headers = await parser.ReadHeadersAsync(stream, cancellationToken);
        if (headers.Count == 0)
        {
            return null;
        }

        var id = headers.FirstOrDefault(h => h.Name.Equals("Message-ID", StringComparison.OrdinalIgnoreCase))?.Value.Trim();
        DateTimeOffset? date = headers.FirstOrDefault(h => h.Name.Equals("Date", StringComparison.OrdinalIgnoreCase))?.Value is { } text
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
        return new MailHead(id, date);
    }

    private static async IAsyncEnumerable<Incoming> ReadAsync(
        Stream file,
        ImportKind kind,
        TransferOptions limits,
        Func<bool> overLimit,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case ImportKind.Mbox:
                await foreach (var message in Mbox.ReadAsync(file, limits.MaxMessageBytes, cancellationToken))
                {
                    yield return new Incoming(message.Content, message.Date, message.Seen, message.TooLarge);
                }

                break;
            case ImportKind.Eml:
                {
                    if (file.Length > limits.MaxMessageBytes)
                    {
                        yield return new Incoming([], null, false, true);
                        break;
                    }

                    // Exactly the length of the file: no growing buffer, no copy.
                    var content = new byte[file.Length];
                    await file.ReadExactlyAsync(content, cancellationToken);
                    yield return new Incoming(content, null, false, false);
                    break;
                }

            case ImportKind.Zip:
                {
                    using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                    if (archive.Entries.Count > limits.MaxZipEntries)
                    {
                        throw new InvalidDataException("The zip holds too many files.");
                    }

                    long unpacked = 0;
                    foreach (var entry in archive.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        // Names are never used (nothing is unpacked to disk); folders and files that are not mail by name are passed over.
                        if (entry.Length == 0 && entry.FullName.EndsWith('/') || !entry.Name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // Over the limit of one import already: counted without being unpacked.
                        if (overLimit() || entry.Length > limits.MaxMessageBytes)
                        {
                            yield return new Incoming([], null, false, true);
                            continue;
                        }

                        Incoming result;
                        try
                        {
                            var (content, consumed, tooLarge) = await ReadEntryAsync(entry, limits.MaxMessageBytes, limits.MaxUnpackedBytes - unpacked, cancellationToken);
                            unpacked += consumed;
                            result = tooLarge ? new Incoming([], null, false, true) : new Incoming(content, entry.LastWriteTime, false, false);
                        }
                        catch (InvalidDataException)
                        {
                            // One damaged (or encrypted) entry does not end the import: it is counted as not readable.
                            result = new Incoming([], null, false, false, Unreadable: true);
                        }

                        yield return result;
                    }

                    break;
                }
        }
    }

    /// <summary>
    /// Reads one zip entry. The size in the zip is the writer's word: the array is made for it, but what is really read is what is counted, against
    /// both the limit of one mail and what is left of the budget of the whole zip.
    /// </summary>
    private static async Task<(byte[] Content, long Consumed, bool TooLarge)> ReadEntryAsync(ZipArchiveEntry entry, long maxMessageBytes, long budget, CancellationToken cancellationToken)
    {
        await using var source = await entry.OpenAsync(cancellationToken);
        var declared = (int)Math.Min(Math.Max(entry.Length, 0), maxMessageBytes);
        using var memory = new MemoryStream(declared);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(ReadChunk);
        try
        {
            long consumed = 0;
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, ReadChunk), cancellationToken)) > 0)
            {
                consumed += read;
                if (consumed > budget)
                {
                    throw new UnpackedLimitException();
                }

                if (memory.Length + read > maxMessageBytes)
                {
                    return ([], consumed, true);
                }

                memory.Write(buffer, 0, read);
            }

            // The array of the size the zip gave is the mail when the zip told the truth: it is used as it is, not copied.
            var whole = memory.TryGetBuffer(out var segment) && segment.Offset == 0 && segment.Array!.Length == memory.Length ? segment.Array : memory.ToArray();
            return (whole, consumed, false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
