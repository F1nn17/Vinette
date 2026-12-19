using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>What an import did.</summary>
/// <param name="Imported">How many mails were put into the folder.</param>
/// <param name="Skipped">How many were left out on purpose: too large, over the limit of one import, or the same mail twice in the file.</param>
/// <param name="Failed">How many could not be put in: not a mail, or the mail server refused it.</param>
public sealed record ImportResult(int Imported, int Skipped, int Failed);

/// <summary>
/// Taking a folder out and putting mail in (VIN-232, ADR-0029): <c>GET /folders/{folder}/export?format=mbox|zip</c> and <c>POST /folders/{folder}/import</c> (the body is the file
/// itself: an <c>.mbox</c> file, one mail (<c>.eml</c>) or a zip of mails). Mail is untrusted content: it is moved as the bytes it is and never parsed as markup, an export is always a
/// download, an import is bounded in size, in number and in unpacked size, and an upload that is not mail is refused. One import or export per mailbox at a time.
/// </summary>
public static class TransferEndpoints
{
    private const int Batch = 25;
    private const int PageSize = 100;

    private static readonly ConcurrentDictionary<string, byte> Running = new(StringComparer.Ordinal);

    public static IEndpointRouteBuilder MapTransfer(this IEndpointRouteBuilder api)
    {
        api.MapGet("/folders/{folder}/export", ExportAsync)
            .WithName("ExportFolder")
            .WithTags("Mail")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPost("/folders/{folder}/import", ImportAsync)
            .WithName("ImportToFolder")
            .WithTags("Mail")
            .Accepts<IFormFile>("application/octet-stream")
            .Produces<ImportResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static bool TryStart(string mailbox, out IDisposable? release)
    {
        var key = MailboxKey.Of(mailbox);
        if (!Running.TryAdd(key, 0))
        {
            release = null;
            return false;
        }

        release = new Release(key);
        return true;
    }

    private sealed class Release(string key) : IDisposable
    {
        public void Dispose() => Running.TryRemove(key, out _);
    }

    // ---- export ---------------------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ExportAsync(
        string folder,
        string? format,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        IOptions<TransferOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var limits = options.Value;
        if (!limits.Enabled)
        {
            return Problem(StatusCodes.Status404NotFound, "Import and export are not switched on.", ErrorCodes.TransferDisabled);
        }

        var zip = string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase);
        if (!zip && !string.Equals(format ?? "mbox", "mbox", StringComparison.OrdinalIgnoreCase))
        {
            return Problem(StatusCodes.Status400BadRequest, "The format is mbox or zip.", ErrorCodes.BadRequest);
        }

        var credentials = http.GetMailCredentials(sessions);
        if (!TryStart(credentials.Address, out var release))
        {
            return Problem(StatusCodes.Status429TooManyRequests, "A transfer of this mailbox is already running.", ErrorCodes.TransferBusy);
        }

        using (release)
        {
            // First the list (cheap, no bodies): the folder must exist, fit the limits and is then read in the same order as it was counted.
            var items = new List<MessageListItem>();
            MessageCursor? after = null;
            long bytes = 0;
            do
            {
                var page = await gateway.ExecuteAsync(
                    credentials,
                    (session, token) => session.ListMessagesAsync(new MessageListQuery(folder, after, PageSize, NewestFirst: false, IncludePreview: false), token),
                    cancellationToken);
                foreach (var item in page.Items)
                {
                    items.Add(item);
                    bytes += item.Size;
                }

                if (items.Count > limits.MaxExportMessages || bytes > limits.MaxExportBytes)
                {
                    return Problem(StatusCodes.Status413PayloadTooLarge, "The folder is too large for one export.", ErrorCodes.ExportTooLarge);
                }

                after = page.Next;
            }
            while (after is not null);

            var name = TransferNames.ExportName(folder, zip ? ".zip" : ".mbox");
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.ContentType = zip ? "application/zip" : "application/mbox";
            http.Response.Headers.ContentDisposition = TransferNames.Attachment(name);
            var exported = 0;
            var skipped = 0;
            var body = http.Response.Body;
            {
                ZipArchive? archive = zip ? new ZipArchive(body, ZipArchiveMode.Create, leaveOpen: true) : null;
                try
                {
                    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in items)
                    {
                        MessageSource source;
                        try
                        {
                            source = await gateway.ExecuteAsync(credentials, (session, token) => session.GetMessageAsync(item.Id, token), cancellationToken);
                        }
                        catch (Exception exception) when (exception is MailMessageTooLargeException or MailMessageNotFoundException)
                        {
                            skipped++;
                            continue;
                        }

                        if (archive is null)
                        {
                            await Mbox.WriteAsync(body, source.Content, item.Date, source.Seen, cancellationToken);
                        }
                        else
                        {
                            var entryName = TransferNames.EntryName(exported + 1, item.Subject, used);
                            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                            entry.LastWriteTime = item.Date;
                            await using var target = await entry.OpenAsync(cancellationToken);
                            await target.WriteAsync(source.Content, cancellationToken);
                        }

                        exported++;
                    }
                }
                finally
                {
                    if (archive is not null)
                    {
                        await archive.DisposeAsync();
                    }
                }
            }

            audit.Record(new AuditEvent("folder.export", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string>
            {
                ["format"] = zip ? "zip" : "mbox",
                ["messages"] = exported.ToString(CultureInfo.InvariantCulture),
                ["skipped"] = skipped.ToString(CultureInfo.InvariantCulture),
            }));
            return Results.Empty;
        }
    }

    // ---- import ---------------------------------------------------------------------------------------------------------------------------------------

    private sealed record Incoming(byte[] Content, DateTimeOffset? Date, bool Seen, bool TooLarge);

    private static async Task<IResult> ImportAsync(
        string folder,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        IMessageParser parser,
        IOptions<TransferOptions> options,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var limits = options.Value;
        if (!limits.Enabled)
        {
            return Problem(StatusCodes.Status404NotFound, "Import and export are not switched on.", ErrorCodes.TransferDisabled);
        }

        if (http.Request.ContentLength is { } length && length > limits.MaxImportBytes)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, "The file is too large.", ErrorCodes.ImportTooLarge);
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } ceiling)
        {
            ceiling.MaxRequestBodySize = limits.MaxImportBytes;
        }

        var credentials = http.GetMailCredentials(sessions);
        if (!TryStart(credentials.Address, out var release))
        {
            return Problem(StatusCodes.Status429TooManyRequests, "A transfer of this mailbox is already running.", ErrorCodes.TransferBusy);
        }

        using (release)
        {
            await using var file = await SpoolAsync(http.Request.Body, limits.MaxImportBytes, cancellationToken);
            if (file is null)
            {
                return Problem(StatusCodes.Status413PayloadTooLarge, "The file is too large.", ErrorCodes.ImportTooLarge);
            }

            var kind = Detect(file);
            if (kind == Kind.Unknown)
            {
                return Problem(StatusCodes.Status400BadRequest, "The file is not an mbox file, a mail or a zip of mails.", ErrorCodes.ImportInvalid);
            }

            var imported = 0;
            var skipped = 0;
            var failed = 0;
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var pending = new List<(byte[] Content, DateTimeOffset Date, bool Seen)>();
            var total = 0;

            async Task FlushAsync()
            {
                if (pending.Count == 0)
                {
                    return;
                }

                var batch = pending.ToArray();
                pending.Clear();
                var outcome = await gateway.ExecuteAsync(
                    credentials,
                    async (session, token) =>
                    {
                        var done = 0;
                        var bad = 0;
                        foreach (var (content, date, seen) in batch)
                        {
                            try
                            {
                                _ = await session.AppendMessageAsync(folder, content, seen, draft: false, date, token);
                                done++;
                            }
                            catch (Exception exception) when (exception is not (OperationCanceledException or MailFolderNotFoundException or MailUnavailableException or MailBusyException or MailAccessRevokedException))
                            {
                                bad++;
                            }
                        }

                        return (done, bad);
                    },
                    cancellationToken,
                    safeToRepeat: false);
                imported += outcome.done;
                failed += outcome.bad;
            }

            try
            {
                await foreach (var incoming in ReadAsync(file, kind, limits, cancellationToken))
                {
                    total++;
                    if (total > limits.MaxImportMessages)
                    {
                        skipped++;
                        continue;
                    }

                    if (incoming.TooLarge)
                    {
                        skipped++;
                        continue;
                    }

                    var headers = await ReadHeadersAsync(parser, incoming.Content, cancellationToken);
                    if (headers is null)
                    {
                        failed++;
                        continue;
                    }

                    // The same mail twice in one file (same Message-ID) is put in once.
                    if (headers.MessageId is { Length: > 0 } id && !seenIds.Add(id))
                    {
                        skipped++;
                        continue;
                    }

                    pending.Add((incoming.Content, incoming.Date ?? headers.Date ?? DateTimeOffset.UtcNow, incoming.Seen));
                    if (pending.Count >= Batch)
                    {
                        await FlushAsync();
                    }
                }

                await FlushAsync();
            }
            catch (FormatException)
            {
                return Problem(StatusCodes.Status400BadRequest, "The file is not an mbox file, a mail or a zip of mails.", ErrorCodes.ImportInvalid);
            }
            catch (InvalidDataException)
            {
                return Problem(StatusCodes.Status400BadRequest, "The file is not an mbox file, a mail or a zip of mails.", ErrorCodes.ImportInvalid);
            }
            finally
            {
                audit.Record(new AuditEvent("folder.import", failed == 0 && imported > 0 ? "succeeded" : imported > 0 ? "partial" : "failed", credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string>
                {
                    ["imported"] = imported.ToString(CultureInfo.InvariantCulture),
                    ["skipped"] = skipped.ToString(CultureInfo.InvariantCulture),
                    ["failed"] = failed.ToString(CultureInfo.InvariantCulture),
                }));
            }

            if (total == 0)
            {
                return Problem(StatusCodes.Status400BadRequest, "The file holds no mail.", ErrorCodes.ImportInvalid);
            }

            return Results.Ok(new ImportResult(imported, skipped, failed));
        }
    }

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

    private enum Kind
    {
        Unknown,
        Mbox,
        Zip,
        Eml,
    }

    /// <summary>Keeps the upload in a temporary file (deleted when it is closed) so that a zip can be read; null when it is longer than the limit.</summary>
    private static async Task<FileStream?> SpoolAsync(Stream body, long limit, CancellationToken cancellationToken)
    {
        var file = new FileStream(Path.Combine(Path.GetTempPath(), "vinette-import-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > limit)
                {
                    await file.DisposeAsync();
                    return null;
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            file.Position = 0;
            return file;
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await file.DisposeAsync();
            return null;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private static Kind Detect(FileStream file)
    {
        var head = new byte[512];
        var read = file.Read(head, 0, head.Length);
        file.Position = 0;
        if (read >= 4 && head[0] == 'P' && head[1] == 'K' && head[2] == 3 && head[3] == 4)
        {
            return Kind.Zip;
        }

        var text = System.Text.Encoding.Latin1.GetString(head, 0, read).TrimStart('\r', '\n', ' ');
        if (text.StartsWith("From ", StringComparison.Ordinal))
        {
            return Kind.Mbox;
        }

        // A single mail: header lines ("Name: value") first. Binary files, scripts and pages do not look like that.
        var first = text.Split('\n').FirstOrDefault()?.TrimEnd('\r') ?? string.Empty;
        var colon = first.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && first[..colon].All(c => c is > ' ' and < (char)127 and not ':') && read > 0 ? Kind.Eml : Kind.Unknown;
    }

    private static async IAsyncEnumerable<Incoming> ReadAsync(FileStream file, Kind kind, TransferOptions limits, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case Kind.Mbox:
                await foreach (var message in Mbox.ReadAsync(file, limits.MaxMessageBytes, cancellationToken))
                {
                    yield return new Incoming(message.Content, message.Date, message.Seen, message.TooLarge);
                }

                break;
            case Kind.Eml:
                {
                    if (file.Length > limits.MaxMessageBytes)
                    {
                        yield return new Incoming([], null, false, true);
                        break;
                    }

                    using var memory = new MemoryStream();
                    await file.CopyToAsync(memory, cancellationToken);
                    yield return new Incoming(memory.ToArray(), null, false, false);
                    break;
                }

            case Kind.Zip:
                {
                    using var archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                    if (archive.Entries.Count > limits.MaxZipEntries)
                    {
                        throw new InvalidDataException("The zip holds too many files.");
                    }

                    long unpacked = 0;
                    foreach (var entry in archive.Entries)
                    {
                        // Names are never used (nothing is unpacked to disk); folders and files that are not mail by name are passed over.
                        if (entry.Length == 0 && entry.FullName.EndsWith('/') || !entry.Name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (entry.Length > limits.MaxMessageBytes)
                        {
                            yield return new Incoming([], null, false, true);
                            continue;
                        }

                        unpacked += entry.Length;
                        if (unpacked > limits.MaxImportBytes * 4)
                        {
                            throw new InvalidDataException("The zip unpacks to too much.");
                        }

                        // The size in the zip is the writer's word: what is read is counted, not trusted.
                        await using var source = await entry.OpenAsync(cancellationToken);
                        using var memory = new MemoryStream();
                        var buffer = new byte[81920];
                        var oversize = false;
                        int read;
                        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                        {
                            if (memory.Length + read > limits.MaxMessageBytes)
                            {
                                oversize = true;
                                break;
                            }

                            memory.Write(buffer, 0, read);
                        }

                        yield return oversize ? new Incoming([], null, false, true) : new Incoming(memory.ToArray(), entry.LastWriteTime, false, false);
                    }

                    break;
                }
        }
    }
}

/// <summary>Names of the files an export makes, and the header that makes a browser save them.</summary>
internal static class TransferNames
{
    public static string ExportName(string folder, string extension)
    {
        var stem = AttachmentFileName.Sanitize(folder.Replace('/', '-').Replace('.', '-'), "mail");
        if (stem.Length > 80)
        {
            stem = stem[..80].TrimEnd(' ', '.', '_');
        }

        return (stem.Length == 0 ? "mail" : stem) + extension;
    }

    /// <summary>A name inside a zip: a running number and the subject, cleaned; no path, no way out of the folder it is unpacked in.</summary>
    public static string EntryName(int number, string? subject, HashSet<string> used)
    {
        var stem = AttachmentFileName.Sanitize(subject, "message");
        if (stem.Length > 80)
        {
            stem = stem[..80].TrimEnd(' ', '.', '_');
        }

        return MessageToolsEndpoints.Unique(number.ToString("D5", CultureInfo.InvariantCulture) + " " + (stem.Length == 0 ? "message" : stem) + ".eml", used);
    }

    public static string Attachment(string name) =>
        new System.Net.Mime.ContentDisposition { DispositionType = "attachment", FileName = name }.ToString();
}
