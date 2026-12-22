using System.Text;

namespace Vinette.Core.Calendar;

/// <summary>Lines: folding, unfolding, escaping and splitting.</summary>
public static partial class ICalCodec
{
    // ----- lines -----

    private static void AppendLine(StringBuilder sb, string line)
    {
        // Lines are folded at 75 octets (RFC 5545 3.1), never in the middle of a character.
        var bytes = 0;
        var chunk = new StringBuilder();
        Span<char> units = stackalloc char[2];
        foreach (var rune in line.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > 75)
            {
                _ = sb.Append(chunk).Append("\r\n ");
                _ = chunk.Clear();
                bytes = 1;
            }

            _ = chunk.Append(units[..rune.EncodeToUtf16(units)]);
            bytes += size;
        }

        _ = sb.Append(chunk).Append("\r\n");
    }

    /// <summary>Escapes a text value (RFC 5545 3.3.11): a line break in it cannot start another property.</summary>
    internal static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\n", StringComparison.Ordinal);

    internal static string Unescape(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                _ = sb.Append(text[i] is 'n' or 'N' ? '\n' : text[i]);
            }
            else
            {
                _ = sb.Append(text[i]);
            }
        }

        return sb.ToString();
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    private static List<string> UnfoldedLines(string text)
    {
        var lines = new List<string>();
        foreach (var piece in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (piece.Length > 0 && (piece[0] == ' ' || piece[0] == '\t') && lines.Count > 0)
            {
                lines[^1] += piece[1..];
            }
            else if (piece.Trim().Length > 0)
            {
                lines.Add(piece.TrimEnd());
            }

            if (lines.Count > MaxLines)
            {
                break;
            }
        }

        return lines;
    }

    private static List<Line> Lines(string text)
    {
        var result = new List<Line>();
        foreach (var raw in UnfoldedLines(text))
        {
            // The name and parameters end at the first colon outside quotes.
            var quoted = false;
            var colon = -1;
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '"')
                {
                    quoted = !quoted;
                }
                else if (raw[i] == ':' && !quoted)
                {
                    colon = i;
                    break;
                }
            }

            if (colon <= 0)
            {
                continue;
            }

            var head = raw[..colon];
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            var parts = SplitOutsideQuotes(head, ';');
            var name = parts[0].Trim().ToUpperInvariant();
            foreach (var part in parts.Skip(1))
            {
                var eq = part.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    parameters[part[..eq].Trim().ToUpperInvariant()] = part[(eq + 1)..].Trim().Trim('"');
                }
            }

            // A name with a group prefix (item1.EMAIL) is read without it.
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            result.Add(new Line(dot >= 0 ? name[(dot + 1)..] : name, parameters, raw[(colon + 1)..], raw));
        }

        return result;
    }

    private static List<string> SplitOutsideQuotes(string text, char separator)
    {
        var parts = new List<string>();
        var quoted = false;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                quoted = !quoted;
            }
            else if (text[i] == separator && !quoted)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }
}
