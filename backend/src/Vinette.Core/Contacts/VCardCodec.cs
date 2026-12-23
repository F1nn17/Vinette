using System.Text;

namespace Vinette.Core.Contacts;

/// <summary>
/// Reads and writes the part of vCard (RFC 6350, and 3.0 of RFC 2426) that Vinette shows: name, addresses, numbers, company, note, groups. What
/// else a card holds (photo, birthday, addresses, properties of other programs) is kept as it was when a card is changed. A card from outside is
/// untrusted: its size, the number of lines and what it holds are bounded, and nothing in it is ever executed or fetched.
/// </summary>
public static class VCardCodec
{
    /// <summary>The largest card read, in characters; a bigger one is not a contact (a photo of a few megabytes is not shown anyway).</summary>
    public const int MaxCardLength = 1_000_000;

    private static readonly string[] OwnProperties = ["BEGIN", "END", "VERSION", "PRODID", "UID", "FN", "N", "EMAIL", "TEL", "ORG", "NOTE", "CATEGORIES", "REV"];

    /// <summary>The most cards one import reads (a file with more is refused, not cut).</summary>
    public const int MaxImportCards = 2000;

    /// <summary>
    /// The cards of a <c>.vcf</c> file, each as text from <c>BEGIN:VCARD</c> to <c>END:VCARD</c> with CRLF line ends; what lies between cards is dropped, and a card
    /// that starts again before it ends is not a card. At most <see cref="MaxImportCards"/> + 1 are returned (one more than may be imported, so a caller can tell the file is too big).
    /// </summary>
    public static List<string> SplitCards(string text)
    {
        var cards = new List<string>();
        StringBuilder? current = null;
        foreach (var piece in text.Split('\n'))
        {
            var line = piece.TrimEnd('\r');
            var head = line.Trim();
            if (head.Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                current = new StringBuilder();
                _ = current.Append(line).Append("\r\n");
            }
            else if (current is not null && head.Equals("END:VCARD", StringComparison.OrdinalIgnoreCase))
            {
                _ = current.Append(line).Append("\r\n");
                cards.Add(current.ToString());
                current = null;
                if (cards.Count > MaxImportCards)
                {
                    break;
                }
            }
            else if (current is not null)
            {
                _ = current.Append(line).Append("\r\n");
                if (current.Length > MaxCardLength)
                {
                    current = null; // too big to be a contact; the rest of it is skipped up to the next BEGIN
                    cards.Add(string.Empty);
                }
            }
        }

        return cards;
    }

    /// <summary>The card with a <c>UID</c> (the given one is added if it has none), so that it keeps its identity on the server.</summary>
    public static string EnsureUid(string card, string uid)
    {
        if (Lines(card).Any(l => l.Name == "UID"))
        {
            return card;
        }

        var end = card.LastIndexOf("END:VCARD", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? card : card.Insert(end, "UID:" + Escape(uid) + "\r\n");
    }

    /// <summary>One line of a card: the property (without a group prefix), its parameters and its raw value.</summary>
    private sealed record Line(string Name, string Parameters, string Value, string Unfolded);

    /// <summary>Reads a card; null if it is not a vCard or has nothing to show (no name and no address).</summary>
    public static Contact? Parse(string id, string? etag, string card)
    {
        if (card.Length is 0 or > MaxCardLength)
        {
            return null;
        }

        var lines = Lines(card);
        if (lines.Count < 2 || lines[0].Name != "BEGIN" || !lines[0].Value.Equals("VCARD", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var read = new CardFields();
        foreach (var line in lines.Skip(1))
        {
            if (line.Name == "END")
            {
                break;
            }

            read.Take(line);
        }

        var name = read.ShownName();
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return new Contact(
            id,
            etag,
            string.IsNullOrWhiteSpace(read.Uid) ? id : read.Uid.Trim(),
            Cap(name, ContactInput.MaxTextLength),
            read.Emails,
            read.Phones,
            Cap(read.Organization ?? string.Empty, ContactInput.MaxTextLength),
            Cap(read.Note ?? string.Empty, ContactInput.MaxNoteLength),
            [.. read.Groups.Distinct(StringComparer.CurrentCultureIgnoreCase).Take(ContactInput.MaxItems)]);
    }

    /// <summary>The properties of a card that Vinette shows, as they are read; of a single one the first counts.</summary>
    private sealed class CardFields
    {
        private string? fullName;
        private string? structuredName;

        public string? Uid { get; private set; }

        public string? Organization { get; private set; }

        public string? Note { get; private set; }

        public List<ContactEmail> Emails { get; } = [];

        public List<ContactPhone> Phones { get; } = [];

        public List<string> Groups { get; } = [];

        public void Take(Line line)
        {
            switch (line.Name)
            {
                case "UID":
                    Uid ??= Unescape(line.Value);
                    break;
                case "FN":
                    fullName ??= Unescape(line.Value).Trim();
                    break;
                case "N":
                    structuredName ??= NameFromN(line.Value);
                    break;
                case "EMAIL" when Emails.Count < ContactInput.MaxItems && Unescape(line.Value).Trim() is { Length: > 0 } email:
                    Emails.Add(new ContactEmail(email, TypeOf(line.Parameters, "work", "home")));
                    break;
                case "TEL" when Phones.Count < ContactInput.MaxItems && Unescape(line.Value).Trim() is { Length: > 0 } phone:
                    Phones.Add(new ContactPhone(StripTel(phone), TypeOf(line.Parameters, "work", "home", "cell", "fax")));
                    break;
                case "ORG":
                    Organization ??= string.Join(", ", Split(line.Value, ';').Select(Unescape).Where(p => p.Length > 0));
                    break;
                case "NOTE":
                    Note ??= Unescape(line.Value);
                    break;
                case "CATEGORIES":
                    Groups.AddRange(Split(line.Value, ',').Select(g => Unescape(g).Trim()).Where(g => g.Length > 0));
                    break;
            }
        }

        /// <summary>The full name, else the name from its parts, else the organization, else the first address; empty if there is none.</summary>
        public string ShownName()
        {
            var name = !string.IsNullOrWhiteSpace(fullName) ? fullName : !string.IsNullOrWhiteSpace(structuredName) ? structuredName : Organization ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = Emails.Count > 0 ? Emails[0].Value : string.Empty;
            }

            return name;
        }
    }

    /// <summary>
    /// The text of a card for the contact. With <paramref name="existing"/> (the card as it is on the server) what Vinette does not show is carried
    /// over and the version of the card is kept; without it, a new 3.0 card is made.
    /// </summary>
    public static string Write(string uid, ContactInput input, string? existing = null)
    {
        var kept = new List<string>();
        var version = "3.0";
        string? existingN = null;
        string? existingFn = null;
        if (existing is { Length: > 0 and <= MaxCardLength })
        {
            var lines = Lines(existing);
            if (lines.Count >= 2 && lines[0].Name == "BEGIN")
            {
                foreach (var line in lines.Skip(1))
                {
                    if (line.Name == "VERSION" && line.Value is "4.0" or "3.0" or "2.1")
                    {
                        version = line.Value;
                    }
                    else if (line.Name == "N")
                    {
                        existingN = line.Unfolded;
                    }
                    else if (line.Name == "FN")
                    {
                        existingFn = Unescape(line.Value).Trim();
                    }
                    else if (line.Name == "END")
                    {
                        break;
                    }
                    else if (!OwnProperties.Contains(line.Name, StringComparer.Ordinal))
                    {
                        kept.Add(line.Unfolded);
                    }
                }
            }
        }

        var four = version == "4.0";
        var sb = new StringBuilder();
        Add(sb, "BEGIN:VCARD");
        Add(sb, "VERSION:" + version);
        Add(sb, "PRODID:-//Vinette//Contacts//EN");
        Add(sb, "UID:" + Escape(uid));
        Add(sb, "FN:" + Escape(input.Name.Trim()));
        // N is required by 2.1 and 3.0; a card that had one keeps it while the name is the one it had.
        Add(sb, existingN is not null && string.Equals(existingFn, input.Name.Trim(), StringComparison.Ordinal) ? existingN : "N:" + NFrom(input.Name.Trim()));
        foreach (var e in input.Emails)
        {
            Add(sb, "EMAIL" + TypeParam(e.Type, four ? null : "INTERNET") + ":" + Escape(e.Value.Trim()));
        }

        foreach (var p in input.Phones)
        {
            Add(sb, "TEL" + TypeParam(p.Type, null) + ":" + Escape(p.Value.Trim()));
        }

        if (input.Organization.Trim().Length > 0)
        {
            Add(sb, "ORG:" + Escape(input.Organization.Trim()));
        }

        if (input.Note.Length > 0)
        {
            Add(sb, "NOTE:" + Escape(input.Note));
        }

        if (input.Groups.Count > 0)
        {
            Add(sb, "CATEGORIES:" + string.Join(',', input.Groups.Select(g => Escape(g.Trim()))));
        }

        Add(sb, "REV:" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        foreach (var k in kept)
        {
            Add(sb, k);
        }

        Add(sb, "END:VCARD");
        return sb.ToString();
    }

    private static string TypeParam(string? type, string? extra)
    {
        // A type is a word (HOME, WORK, CELL): whatever else the user typed (a semicolon, a colon, a quote, a line break) would start a parameter or a property of its own.
        var types = new List<string>();
        if (extra is not null)
        {
            types.Add(extra);
        }

        var word = type is null ? string.Empty : new string(type.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray()).ToUpperInvariant();
        if (word.Length > 0)
        {
            types.Add(word);
        }

        return types.Count == 0 ? string.Empty : ";TYPE=" + string.Join(',', types);
    }

    private static string TypeOf(string parameters, params string[] known)
    {
        var lower = parameters.ToLowerInvariant();
        foreach (var k in known)
        {
            if (lower.Contains(k, StringComparison.Ordinal))
            {
                return k;
            }
        }

        // 3.0 writes "cell", 2.1 "cell" too; the "mobile" of some programs is the same
        return lower.Contains("mobile", StringComparison.Ordinal) && known.Contains("cell") ? "cell" : string.Empty;
    }

    private static string StripTel(string phone) => phone.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? phone[4..] : phone;

    private static string Cap(string text, int max) => text.Length > max ? text[..max] : text;

    /// <summary>"Family;Given;;;" from "Given Family" (the last word is the family name); a one-word name is the given name.</summary>
    private static string NFrom(string name)
    {
        var at = name.LastIndexOf(' ');
        return at <= 0 ? ";" + Escape(name) + ";;;" : Escape(name[(at + 1)..]) + ";" + Escape(name[..at].Trim()) + ";;;";
    }

    /// <summary>"Given Family" from the parts of an N value (family;given;additional;prefix;suffix).</summary>
    private static string NameFromN(string value)
    {
        var parts = Split(value, ';').Select(Unescape).ToArray();
        string Part(int i) => i < parts.Length ? parts[i].Trim() : string.Empty;
        return string.Join(' ', new[] { Part(3), Part(1), Part(2), Part(0), Part(4) }.Where(p => p.Length > 0));
    }

    private static void Add(StringBuilder sb, string line)
    {
        // Folded at 75 octets (RFC 6350 3.2), never inside a multi-byte character; every line ends with CRLF.
        var bytes = 0;
        var first = true;
        foreach (var rune in line.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > (first ? 75 : 74))
            {
                sb.Append("\r\n ");
                bytes = 0;
                first = false;
            }

            sb.Append(rune);
            bytes += size;
        }

        sb.Append("\r\n");
    }

    private static string Escape(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\n", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal);

    private static string Unescape(string text)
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
                sb.Append(text[i] is 'n' or 'N' ? '\n' : text[i]);
            }
            else
            {
                sb.Append(text[i]);
            }
        }

        return sb.ToString();
    }

    /// <summary>Splits at the separator that is not escaped with a backslash.</summary>
    private static List<string> Split(string text, char separator)
    {
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
            }
            else if (text[i] == separator)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>The lines of a card with the folding undone (a line that starts with a space or a tab goes on the one before) and the group prefix of a property removed.</summary>
    private static List<Line> Lines(string card)
    {
        var raw = new List<string>();
        foreach (var piece in card.Split('\n'))
        {
            var text = piece.TrimEnd('\r');
            if (text.Length > 0 && text[0] is ' ' or '\t' && raw.Count > 0)
            {
                raw[^1] += text[1..];
            }
            else if (text.Length > 0)
            {
                raw.Add(text);
            }

            if (raw.Count > 5000)
            {
                break; // a card of that many lines is not a contact
            }
        }

        var lines = new List<Line>(raw.Count);
        foreach (var text in raw)
        {
            var colon = ValueStart(text);
            if (colon < 0)
            {
                continue;
            }

            var head = text[..colon];
            var semi = head.IndexOf(';', StringComparison.Ordinal);
            var name = semi < 0 ? head : head[..semi];
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            if (dot >= 0)
            {
                name = name[(dot + 1)..];
            }

            lines.Add(new Line(name.Trim().ToUpperInvariant(), semi < 0 ? string.Empty : head[semi..], text[(colon + 1)..], text));
        }

        return lines;
    }

    /// <summary>The position of the colon that ends the name and parameters (a colon inside a quoted parameter value does not count).</summary>
    private static int ValueStart(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                quoted = !quoted;
            }
            else if (line[i] == ':' && !quoted)
            {
                return i;
            }
        }

        return -1;
    }
}
