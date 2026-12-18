using System.IO.Compression;
using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>One header line of a message.</summary>
/// <param name="Name">The field name.</param>
/// <param name="Value">The decoded value; text, never markup (it is shown as plain text).</param>
public sealed record HeaderDto(string Name, string Value);

/// <summary>The header lines of a message.</summary>
/// <param name="Items">In the order of the mail; at most 300, each value cut at 4000 characters.</param>
public sealed record MessageHeadersDto(IReadOnlyList<HeaderDto> Items);

/// <summary>
/// What a reader does with a message besides reading it (VIN-216): <c>GET /messages/{id}/headers</c> (all header lines, as text), <c>/source</c> (the mail
/// as an <c>.eml</c> file) and <c>/attachments-archive</c> (all attachments in one zip). Files are always downloads (<c>Content-Disposition: attachment</c>,
/// <c>nosniff</c>, a CSP that forbids everything); nothing here is ever shown as a page.
/// </summary>
public static class MessageToolsEndpoints
{
    /// <summary>The most files in one archive.</summary>
    public const int MaxArchiveFiles = 200;

    /// <summary>The most bytes of attachments (as the message says they are) in one archive.</summary>
    public const long MaxArchiveBytes = 64L * 1024 * 1024;

    public static IEndpointRouteBuilder MapMessageTools(this IEndpointRouteBuilder api)
    {
        api.MapGet("/messages/{id}/headers", HeadersAsync)
            .WithName("GetMessageHeaders")
            .WithTags("Mail")
            .Produces<MessageHeadersDto>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapGet("/messages/{id}/source", SourceAsync)
            .WithName("DownloadMessageSource")
            .WithTags("Mail")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapGet("/messages/{id}/attachments-archive", ArchiveAsync)
            .WithName("DownloadAttachmentsArchive")
            .WithTags("Mail")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static Task<MessageSource> LoadAsync(MessageId id, HttpContext http, IMailGateway gateway, SessionService sessions, CancellationToken cancellationToken) =>
        gateway.ExecuteAsync(http.GetMailCredentials(sessions), (session, token) => session.GetMessageAsync(id, token), cancellationToken);

    /// <summary>Makes a download safe: whatever the file is, a browser must save it, never show it, never guess a type for it.</summary>
    private static void AsDownload(HttpContext http)
    {
        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, no-store";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        headers["Referrer-Policy"] = "no-referrer";
    }

    private static async Task<IResult> HeadersAsync(MessageId id, HttpContext http, IMailGateway gateway, SessionService sessions, IMessageParser parser, CancellationToken cancellationToken)
    {
        var source = await LoadAsync(id, http, gateway, sessions, cancellationToken);
        using var stream = new MemoryStream(source.Content, writable: false);
        var headers = await parser.ReadHeadersAsync(stream, cancellationToken);
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new MessageHeadersDto([.. headers.Select(h => new HeaderDto(h.Name, h.Value))]));
    }

    /// <summary>The mail exactly as the server holds it, as a file named after the subject.</summary>
    private static async Task<IResult> SourceAsync(MessageId id, HttpContext http, IMailGateway gateway, SessionService sessions, IMessageParser parser, CancellationToken cancellationToken)
    {
        var source = await LoadAsync(id, http, gateway, sessions, cancellationToken);
        using var stream = new MemoryStream(source.Content, writable: false);
        var parsed = await parser.ParseAsync(stream, cancellationToken);
        AsDownload(http);
        return Results.File(source.Content, "application/octet-stream", fileDownloadName: NameFor(parsed.Subject, ".eml"));
    }

    /// <summary>
    /// All the attachments of the message in one zip. Bounded: at most <see cref="MaxArchiveFiles"/> files and <see cref="MaxArchiveBytes"/> bytes (413
    /// <c>archive_too_large</c>, checked from the sizes the message declares and again as the files are read). Names inside are flat and cleaned (no path,
    /// so nothing can climb out of the folder it is unpacked in) and a repeated name gets a number.
    /// </summary>
    private static async Task<IResult> ArchiveAsync(MessageId id, HttpContext http, IMailGateway gateway, SessionService sessions, IMessageParser parser, CancellationToken cancellationToken)
    {
        var source = await LoadAsync(id, http, gateway, sessions, cancellationToken);
        ParsedMessage parsed;
        using (var stream = new MemoryStream(source.Content, writable: false))
        {
            parsed = await parser.ParseAsync(stream, cancellationToken);
        }

        var files = parsed.Attachments;
        if (files.Count == 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "The message has no attachments.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.NotFound });
        }

        if (files.Count > MaxArchiveFiles || files.Sum(f => f.Size) > MaxArchiveBytes)
        {
            return TooLarge();
        }

        using var output = new MemoryStream();
        long total = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                using var again = new MemoryStream(source.Content, writable: false);
                var content = await parser.ExtractAttachmentAsync(again, file.PartId, cancellationToken);
                if (content is null)
                {
                    continue;
                }

                total += content.Content.LongLength;
                if (total > MaxArchiveBytes)
                {
                    return TooLarge();
                }

                var entry = zip.CreateEntry(Unique(AttachmentFileName.Sanitize(file.FileName, "attachment"), used), CompressionLevel.Fastest);
                await using var target = await entry.OpenAsync(cancellationToken);
                await target.WriteAsync(content.Content, cancellationToken);
            }
        }

        AsDownload(http);
        return Results.File(output.ToArray(), "application/zip", fileDownloadName: NameFor(parsed.Subject, ".zip"));
    }

    private static IResult TooLarge() =>
        Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "The attachments are too many or too large for one archive.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.ArchiveTooLarge });

    /// <summary>The name of a downloaded file made from the subject: cleaned, short, with its extension.</summary>
    internal static string NameFor(string? subject, string extension)
    {
        var stem = AttachmentFileName.Sanitize(subject, "message");
        if (stem.Length > 100)
        {
            stem = stem[..100].TrimEnd(' ', '.', '_');
        }

        return (stem.Length == 0 ? "message" : stem) + extension;
    }

    /// <summary>A name that is not used yet in the archive: <c>a.pdf</c>, <c>a (2).pdf</c>, <c>a (3).pdf</c>.</summary>
    internal static string Unique(string name, HashSet<string> used)
    {
        if (used.Add(name))
        {
            return name;
        }

        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, string.Empty);
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} ({n}){extension}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
