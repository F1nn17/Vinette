using System.Globalization;
using System.Text;

namespace Vinette.Core.Mail;

/// <summary>One mail read out of a <c>.mbox</c> file (VIN-232): its raw bytes, as they are to be stored, and what the file says about it besides.</summary>
/// <param name="Content">The mail as it is (headers and body, the escaping of the file undone). Never parsed as markup.</param>
/// <param name="Date">The date of the "From " line, when it has a readable one.</param>
/// <param name="Seen">The file marks the mail as read (<c>Status: R</c> or the Thunderbird flag).</param>
/// <param name="TooLarge">The mail is longer than the limit: it was read past and its bytes dropped (<paramref name="Content"/> is empty).</param>
public sealed record MboxMessage(byte[] Content, DateTimeOffset? Date, bool Seen, bool TooLarge);

/// <summary>
/// Reads and writes the <c>mboxrd</c> format: mails one after the other, each after a line that starts with <c>From </c>; a line of a mail that starts with
/// <c>From </c> (after any number of <c>&gt;</c>) gets one more <c>&gt;</c> in the file and loses it on reading. Line ends of the mails are kept as they are (a mail
/// that has CRLF keeps it: the bytes of a signed or encrypted mail must not change). Streaming, bounded by the caller's limits; hostile input cannot make it read
/// more than one mail (up to the per-mail limit) into memory.
/// </summary>
public static class Mbox
{
    private static readonly byte[] FromPrefix = "From "u8.ToArray();

    /// <summary>The "From " line of a mail written to a file: a fixed sender (the format asks for one) and the date as the format writes it.</summary>
    public static string FromLine(DateTimeOffset date) =>
        "From MAILER-DAEMON " + date.UtcDateTime.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture).Replace("  ", " ", StringComparison.Ordinal);

    /// <summary>Writes one mail: the separator line, a <c>Status</c> header when it is read (and has none), the mail with its "From " lines escaped, and a blank line.</summary>
    public static async Task WriteAsync(Stream output, ReadOnlyMemory<byte> message, DateTimeOffset date, bool seen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        await output.WriteAsync(Encoding.ASCII.GetBytes(FromLine(date) + "\n"), cancellationToken).ConfigureAwait(false);
        if (seen && !HasHeader(message.Span, "Status"))
        {
            await output.WriteAsync("Status: RO\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        }

        var start = 0;
        var lastEndedWithNewline = true;
        while (start < message.Length)
        {
            var lineEnd = LineEnd(message.Span, start);
            var line = message[start..lineEnd];
            if (NeedsEscape(line.Span))
            {
                await output.WriteAsync(">"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            }

            await output.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            lastEndedWithNewline = EndsWithNewline(line.Span);
            start = lineEnd;
        }

        // The mail ends with a line end, then a blank line: the next separator is always at the start of a line after a blank one.
        await output.WriteAsync((lastEndedWithNewline ? "\n"u8 : "\n\n"u8).ToArray(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the mails of a file one by one. A file that does not start with a "From " line is not an mbox file (<see cref="FormatException"/>). A mail longer
    /// than <paramref name="maxMessageBytes"/> is reported as <see cref="MboxMessage.TooLarge"/> and not kept.
    /// </summary>
    public static async IAsyncEnumerable<MboxMessage> ReadAsync(Stream input, long maxMessageBytes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var lines = new LineReader(input);
        var current = new MemoryStream();
        DateTimeOffset? date = null;
        var started = false;
        var previousBlank = true;
        byte[]? pendingBlank = null;
        var size = 0L;
        var tooLarge = false;
        await foreach (var line in lines.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (previousBlank && line.AsSpan().StartsWith(FromPrefix))
            {
                if (started)
                {
                    yield return Finish(current, date, tooLarge);
                    current = new MemoryStream();
                    size = 0;
                    tooLarge = false;
                }

                started = true;
                pendingBlank = null;
                date = ParseFromLineDate(line);
                previousBlank = false;
                continue;
            }

            if (!started)
            {
                if (IsBlank(line))
                {
                    continue;
                }

                throw new FormatException("The file does not start with a \"From \" line.");
            }

            previousBlank = IsBlank(line);
            if (previousBlank)
            {
                // A blank line may be the separator before the next mail: it is kept back until a line follows that is not a separator.
                if (pendingBlank is not null)
                {
                    Add(pendingBlank);
                }

                pendingBlank = line;
                continue;
            }

            if (pendingBlank is not null)
            {
                Add(pendingBlank);
                pendingBlank = null;
            }

            Add(Unescape(line));
        }

        if (started)
        {
            yield return Finish(current, date, tooLarge);
        }

        void Add(byte[] bytes)
        {
            size += bytes.Length;
            if (size > maxMessageBytes)
            {
                tooLarge = true;
                current.SetLength(0);
                return;
            }

            if (!tooLarge)
            {
                current.Write(bytes);
            }
        }
    }

    private static MboxMessage Finish(MemoryStream message, DateTimeOffset? date, bool tooLarge)
    {
        if (tooLarge)
        {
            return new MboxMessage([], date, false, true);
        }

        var content = message.ToArray();
        if (content.Length > 0 && content[^1] != (byte)'\n')
        {
            content = [.. content, (byte)'\n'];
        }

        return new MboxMessage(content, date, ReadSeen(content), false);
    }

    private static int LineEnd(ReadOnlySpan<byte> span, int start)
    {
        var end = span[start..].IndexOf((byte)'\n');
        return end < 0 ? span.Length : start + end + 1;
    }

    private static bool EndsWithNewline(ReadOnlySpan<byte> line) => line[^1] == (byte)'\n';

    private static bool IsBlank(byte[] line) => line.Length == 1 && line[0] == (byte)'\n' || line.Length == 2 && line[0] == (byte)'\r' && line[1] == (byte)'\n';

    private static bool NeedsEscape(ReadOnlySpan<byte> line)
    {
        var i = 0;
        while (i < line.Length && line[i] == (byte)'>')
        {
            i++;
        }

        return line[i..].StartsWith(FromPrefix);
    }

    private static byte[] Unescape(byte[] line) => line.Length > 1 && line[0] == (byte)'>' && NeedsEscape(line) ? line[1..] : line;

    private static DateTimeOffset? ParseFromLineDate(byte[] line)
    {
        // "From sender Mon Oct 12 09:00:00 2026": the date is what follows the sender.
        var text = Encoding.ASCII.GetString(line).TrimEnd('\r', '\n');
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6)
        {
            return null;
        }

        var tail = string.Join(' ', parts[^5..]);
        return DateTimeOffset.TryParseExact(tail, ["ddd MMM d HH:mm:ss yyyy", "ddd MMM dd HH:mm:ss yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : null;
    }

    private static bool HasHeader(ReadOnlySpan<byte> message, string name)
    {
        var prefix = Encoding.ASCII.GetBytes(name + ":");
        var start = 0;
        while (start < message.Length)
        {
            var end = message[start..].IndexOf((byte)'\n');
            var line = end < 0 ? message[start..] : message.Slice(start, end);
            if (line.IsEmpty || line.Length == 1 && line[0] == (byte)'\r')
            {
                return false;
            }

            if (line.Length >= prefix.Length && Encoding.ASCII.GetString(line[..prefix.Length]).Equals(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (end < 0)
            {
                return false;
            }

            start += end + 1;
        }

        return false;
    }

    /// <summary>Whether the file marks the mail read: <c>Status:</c> with an R, or the Thunderbird <c>X-Mozilla-Status</c> read bit.</summary>
    private static bool ReadSeen(byte[] content)
    {
        var text = Encoding.Latin1.GetString(content, 0, Math.Min(content.Length, 16 * 1024));
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                return false;
            }

            if (line.StartsWith("Status:", StringComparison.OrdinalIgnoreCase) && line.Contains('R', StringComparison.Ordinal))
            {
                return true;
            }

            if (line.StartsWith("X-Mozilla-Status:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line["X-Mozilla-Status:".Length..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags)
                && (flags & 1) == 1)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Lines of a stream, each with its line end, none longer than a bound (a file made of one endless line cannot fill the memory).</summary>
    private sealed class LineReader(Stream input) : IDisposable
    {
        private const int MaxLine = 1024 * 1024;

        private readonly byte[] buffer = new byte[64 * 1024];

        public async IAsyncEnumerable<byte[]> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var line = new MemoryStream();
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                var start = 0;
                while (start < read)
                {
                    var newline = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                    var end = newline < 0 ? read : newline + 1;
                    if (line.Length + (end - start) > MaxLine)
                    {
                        // An endless line is not mail: it is cut here, as a line of its own, so that the memory stays bounded.
                        line.Write(buffer, start, end - start);
                        yield return line.ToArray();
                        line.SetLength(0);
                    }
                    else
                    {
                        line.Write(buffer, start, end - start);
                        if (newline >= 0)
                        {
                            yield return line.ToArray();
                            line.SetLength(0);
                        }
                    }

                    start = end;
                }
            }

            if (line.Length > 0)
            {
                yield return line.ToArray();
            }
        }

        public void Dispose()
        {
        }
    }
}
