using System.IO.Compression;
using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>A parser that reads only the header lines (enough for the import, which looks at Message-ID and Date); it takes nothing else apart.</summary>
internal sealed class HeaderOnlyParser : IMessageParser
{
    public Task<ParsedMessage> ParseAsync(Stream source, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<AttachmentContent?> ExtractAttachmentAsync(Stream source, string partId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async Task<IReadOnlyList<MessageHeader>> ReadHeadersAsync(Stream source, CancellationToken cancellationToken)
    {
        var headers = new List<MessageHeader>();
        using var reader = new StreamReader(source, Encoding.Latin1, false, 1024, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                break;
            }

            headers.Add(new MessageHeader(line[..colon], line[(colon + 1)..].Trim()));
        }

        return headers;
    }
}

internal static class ImportFiles
{
    /// <summary>A mail whose body is <paramref name="bodyBytes"/> of repeated text (it compresses to almost nothing).</summary>
    public static byte[] Mail(string id, int bodyBytes)
    {
        var head = Encoding.ASCII.GetBytes($"From: a@example.org\r\nTo: b@example.org\r\nSubject: {id}\r\nMessage-ID: <{id}@example.org>\r\nDate: Mon, 12 Oct 2026 09:00:00 +0000\r\n\r\n");
        var bytes = new byte[head.Length + bodyBytes];
        head.CopyTo(bytes, 0);
        var line = Encoding.ASCII.GetBytes("The quick brown fox jumps over the lazy dog, again and again.\r\n");
        for (var i = head.Length; i < bytes.Length; i++)
        {
            bytes[i] = line[(i - head.Length) % line.Length];
        }

        return bytes;
    }

    /// <summary>A zip file on disk of <paramref name="count"/> mails; the file is deleted when the stream is closed.</summary>
    public static FileStream Zip(int count, int bodyBytes, string prefix = "m")
    {
        var file = new FileStream(Path.Combine(Path.GetTempPath(), "vinette-test-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < count; i++)
            {
                var entry = archive.CreateEntry($"{prefix}{i:D3}.eml", CompressionLevel.Fastest);
                using var target = entry.Open();
                target.Write(Mail($"{prefix}{i}", bodyBytes));
            }
        }

        file.Position = 0;
        return file;
    }
}
