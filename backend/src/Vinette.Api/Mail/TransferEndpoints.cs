using System.Globalization;
using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>What an import did.</summary>
/// <param name="Imported">How many mails were put into the folder.</param>
/// <param name="Skipped">How many were left out on purpose: too large, over the limit of one import, the same mail twice in the file, or already in the folder.</param>
/// <param name="Failed">How many could not be put in: not a mail, not readable in the zip, or the mail server refused it.</param>
/// <param name="Duplicates">Of the skipped mails, how many were in the folder already (the file was put in before): putting the same file in again adds only what is missing.</param>
/// <param name="Stopped">Why the import ended before the end of the file (<c>timeout</c>, <c>unpacked_limit</c>, <c>unreadable</c>); null when it read all of it. What was done before is counted above and stays in the folder.</param>
public sealed record ImportResult(int Imported, int Skipped, int Failed, int Duplicates = 0, string? Stopped = null);

/// <summary>
/// Taking a folder out and putting mail in (VIN-232, VIN-277, ADR-0030): <c>GET /folders/{folder}/export?format=mbox|zip</c> and <c>POST /folders/{folder}/import</c> (the body is the file
/// itself: an <c>.mbox</c> file, one mail (<c>.eml</c>) or a zip of mails). Mail is untrusted content: it is moved as the bytes it is and never parsed as markup, an export is always a
/// download, an import is bounded in size, in number and in unpacked size (counted as read), and an upload that is not mail is refused. One import or export per mailbox at a time
/// (across instances) and a bounded number at once on one instance (<see cref="TransferGate"/>); what is refused is told when to come back (<c>Retry-After</c>).
/// </summary>
public static class TransferEndpoints
{
    private const int PageSize = 100;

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

    /// <summary>429 when the mailbox is busy, 503 when this instance is full; both say when to come back.</summary>
    private static IResult Refused(HttpContext http, TransferRefusal refusal, TransferOptions limits)
    {
        http.Response.Headers.RetryAfter = limits.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        Vinette.Api.Endpoints.AppMetrics.RequestRefused(refusal == TransferRefusal.Busy ? "transfer_busy" : "transfer_capacity");
        return refusal == TransferRefusal.Busy
            ? Problem(StatusCodes.Status429TooManyRequests, "A transfer of this mailbox is already running.", ErrorCodes.TransferBusy)
            : Problem(StatusCodes.Status503ServiceUnavailable, "The server is moving as much mail as it can. Try again in a moment.", ErrorCodes.TransferCapacity);
    }

    // ---- export ---------------------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ExportAsync(
        string folder,
        string? format,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        TransferGate gate,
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
        var (lease, refusal) = await gate.EnterAsync(credentials.Address, cancellationToken);
        if (lease is null)
        {
            return Refused(http, refusal, limits);
        }

        await using (lease)
        {
            // One limit of time for the whole export, and the shared lock of the mailbox: a transfer that is cut off or has lost its lock stops reading at once.
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(limits.TransferTimeoutMinutes));
            using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, lease.Lost);
            var token = work.Token;

            // First the list (cheap, no bodies): the folder must exist, fit the limits and is then read in the same order as it was counted.
            var items = new List<MessageListItem>();
            MessageCursor? after = null;
            long bytes = 0;
            do
            {
                var page = await gateway.ExecuteAsync(
                    credentials,
                    (session, t) => session.ListMessagesAsync(new MessageListQuery(folder, after, PageSize, NewestFirst: false, IncludePreview: false), t),
                    token);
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

            // A client that takes the download slower than this is cut off: it would hold a slot (and the mailbox) for as long as it likes.
            if (limits.ExportMinBytesPerSecond > 0 && http.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate)
            {
                rate.MinDataRate = new MinDataRate(limits.ExportMinBytesPerSecond, TimeSpan.FromSeconds(30));
            }

            var exported = 0;
            var skipped = 0;
            var outcome = "succeeded";
            var body = http.Response.Body;
            ZipArchive? archive = zip ? new ZipArchive(body, ZipArchiveMode.Create, leaveOpen: true) : null;
            try
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in items)
                {
                    // One mail at a time: what is held is this mail and the buffers of the stream, whatever the size of the folder. The body is awaited,
                    // so a slow client slows the loop (backpressure) instead of piling mail up in memory.
                    MessageSource source;
                    try
                    {
                        source = await gateway.ExecuteAsync(credentials, (session, t) => session.GetMessageAsync(item.Id, t), token);
                    }
                    catch (Exception exception) when (exception is MailMessageTooLargeException or MailMessageNotFoundException)
                    {
                        skipped++;
                        continue;
                    }

                    if (archive is null)
                    {
                        await Mbox.WriteAsync(body, source.Content, item.Date, source.Seen, token);
                    }
                    else
                    {
                        var entryName = TransferNames.EntryName(exported + 1, item.Subject, used);
                        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                        entry.LastWriteTime = item.Date;
                        await using var target = await entry.OpenAsync(token);
                        await target.WriteAsync(source.Content, token);
                    }

                    exported++;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The time ran out or the lock was lost halfway: what was sent is a cut file. The connection is dropped so that the client sees a failed download,
                // not a complete-looking file that ends early.
                outcome = "failed";
                http.Abort();
            }
            finally
            {
                if (archive is not null && outcome == "succeeded")
                {
                    await archive.DisposeAsync();
                }
            }

            audit.Record(new AuditEvent("folder.export", outcome, credentials.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string>
            {
                ["format"] = zip ? "zip" : "mbox",
                ["messages"] = exported.ToString(CultureInfo.InvariantCulture),
                ["skipped"] = skipped.ToString(CultureInfo.InvariantCulture),
            }));
            return Results.Empty;
        }
    }

    // ---- import ---------------------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ImportAsync(
        string folder,
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        IMessageParser parser,
        TransferGate gate,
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
        var (lease, refusal) = await gate.EnterAsync(credentials.Address, cancellationToken);
        if (lease is null)
        {
            return Refused(http, refusal, limits);
        }

        await using (lease)
        {
            // The room for the upload is taken from what the instance has before a byte is read: a full disk is a 503 now, not a failure halfway.
            if (http.Request.ContentLength is { } announced && !lease.TryReserve(announced))
            {
                return Refused(http, TransferRefusal.Capacity, limits);
            }

            var spool = await SpoolAsync(http.Request.Body, limits.MaxImportBytes, lease, cancellationToken);
            if (spool.Outcome == SpoolOutcome.NoRoom)
            {
                return Refused(http, TransferRefusal.Capacity, limits);
            }

            if (spool.File is not { } file)
            {
                return Problem(StatusCodes.Status413PayloadTooLarge, "The file is too large.", ErrorCodes.ImportTooLarge);
            }

            await using (file)
            {
                var kind = ImportEngine.Detect(file);
                if (kind == ImportKind.Unknown)
                {
                    return Problem(StatusCodes.Status400BadRequest, "The file is not an mbox file, a mail or a zip of mails.", ErrorCodes.ImportInvalid);
                }

                var progress = new ImportProgress();
                try
                {
                    // The mails the folder has already, so that the same file put in twice adds only what is missing. Null: not asked for, too many to ask, or not told.
                    IReadOnlySet<string>? existing = limits.DedupeScanMessages > 0
                        ? await gateway.ExecuteAsync(credentials, (session, t) => session.ListMessageIdsAsync(folder, limits.DedupeScanMessages, t), cancellationToken)
                        : null;

                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(limits.TransferTimeoutMinutes));
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, lease.Lost);
                    await ImportEngine.RunAsync(
                        file,
                        kind,
                        limits,
                        parser,
                        existing,
                        (batch, token) => gateway.ExecuteAsync(
                            credentials,
                            async (session, t) =>
                            {
                                var done = 0;
                                var bad = 0;
                                foreach (var (content, date, seen) in batch)
                                {
                                    try
                                    {
                                        _ = await session.AppendMessageAsync(folder, content, seen, draft: false, date, t);
                                        done++;
                                    }
                                    catch (Exception exception) when (exception is not (OperationCanceledException or MailFolderNotFoundException or MailUnavailableException or MailBusyException or MailAccessRevokedException))
                                    {
                                        bad++;
                                    }
                                }

                                return (Done: done, Failed: bad);
                            },
                            token,
                            safeToRepeat: false),
                        progress,
                        stop.Token,
                        cancellationToken);
                }
                catch (Exception exception) when (exception is FormatException or InvalidDataException)
                {
                    return Problem(StatusCodes.Status400BadRequest, "The file is not an mbox file, a mail or a zip of mails.", ErrorCodes.ImportInvalid);
                }
                finally
                {
                    audit.Record(new AuditEvent(
                        "folder.import",
                        progress.Failed == 0 && progress.Imported > 0 && progress.Stopped is null ? "succeeded" : progress.Imported > 0 ? "partial" : "failed",
                        credentials.Address,
                        http.Connection.RemoteIpAddress?.ToString(),
                        new Dictionary<string, string>
                        {
                            ["imported"] = progress.Imported.ToString(CultureInfo.InvariantCulture),
                            ["skipped"] = progress.Skipped.ToString(CultureInfo.InvariantCulture),
                            ["failed"] = progress.Failed.ToString(CultureInfo.InvariantCulture),
                            ["duplicates"] = progress.Duplicates.ToString(CultureInfo.InvariantCulture),
                            ["stopped"] = progress.Stopped ?? string.Empty,
                        }));
                }

                if (progress.Total == 0)
                {
                    return Problem(StatusCodes.Status400BadRequest, "The file holds no mail.", ErrorCodes.ImportInvalid);
                }

                return Results.Ok(new ImportResult(progress.Imported, progress.Skipped, progress.Failed, progress.Duplicates, progress.Stopped));
            }
        }
    }

    private enum SpoolOutcome
    {
        Kept,
        TooLarge,
        NoRoom,
    }

    private readonly record struct Spooled(SpoolOutcome Outcome, FileStream? File);

    /// <summary>
    /// Keeps the upload in a temporary file (deleted when it is closed) so that a zip can be read. The bytes are counted against the limit of one file and
    /// against the room this instance has for uploads (<see cref="TransferGate.TransferLease.TryReserve"/>).
    /// </summary>
    private static async Task<Spooled> SpoolAsync(Stream body, long limit, TransferGate.TransferLease lease, CancellationToken cancellationToken)
    {
        var file = new FileStream(Path.Combine(Path.GetTempPath(), "vinette-import-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer.AsMemory(0, 81920), cancellationToken)) > 0)
                {
                    total += read;
                    if (total > limit)
                    {
                        await file.DisposeAsync();
                        return new Spooled(SpoolOutcome.TooLarge, null);
                    }

                    // The length was announced and reserved; a body without a length (or longer than it said) is reserved as it comes.
                    if (total > lease.ReservedBytes && !lease.TryReserve(total - lease.ReservedBytes))
                    {
                        await file.DisposeAsync();
                        return new Spooled(SpoolOutcome.NoRoom, null);
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            file.Position = 0;
            return new Spooled(SpoolOutcome.Kept, file);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await file.DisposeAsync();
            return new Spooled(SpoolOutcome.TooLarge, null);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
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

    /// <summary>The <c>Content-Disposition</c> value of a download; the name is cleaned the way a name from a mail is (no line break, no control character, no path).</summary>
    public static string Attachment(string name) =>
        new System.Net.Mime.ContentDisposition { DispositionType = "attachment", FileName = AttachmentFileName.Sanitize(name, "download") }.ToString();
}
