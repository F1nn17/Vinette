using System.Globalization;
using System.Text.RegularExpressions;

namespace Vinette.Core.Mail;

/// <summary>The mail that a "List-Unsubscribe" <c>mailto:</c> link asks to send.</summary>
/// <param name="Address">The one address the mail goes to.</param>
/// <param name="Subject">The subject the sender asks for (one line), if any.</param>
/// <param name="Body">The text the sender asks for, if any.</param>
public sealed record UnsubscribeMail(string Address, string? Subject, string? Body);

/// <summary>How a message says that its reader can leave the mailing list (RFC 2369, RFC 8058).</summary>
/// <param name="Links">The <c>https</c> addresses of the header (other schemes are dropped: they are not safe to open or to post to).</param>
/// <param name="Mail">The <c>mailto:</c> way, if there is one.</param>
/// <param name="OneClick">The sender allows leaving with one POST (<c>List-Unsubscribe-Post: List-Unsubscribe=One-Click</c>) and there is an address to post to.</param>
public sealed record UnsubscribeInfo(IReadOnlyList<Uri> Links, UnsubscribeMail? Mail, bool OneClick);

/// <summary>One header line of a message, as the reader may look at it.</summary>
/// <param name="Name">The field name.</param>
/// <param name="Value">The decoded value (one line).</param>
public sealed record MessageHeader(string Name, string Value);

/// <summary>Reads <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c>. The mail is untrusted, so what does not fit the rules is left out, never trusted.</summary>
public static partial class UnsubscribeHeaders
{
    /// <summary>The longest address that is taken.</summary>
    public const int MaxLinkLength = 2000;

    private const int MaxItems = 8;

    /// <summary>The body of the POST that leaves the list with one click (RFC 8058, section 3.1).</summary>
    public const string OneClickBody = "List-Unsubscribe=One-Click";

    /// <summary>What the header says, or null if it offers no usable way.</summary>
    /// <param name="list">The value of <c>List-Unsubscribe</c>.</param>
    /// <param name="post">The value of <c>List-Unsubscribe-Post</c>.</param>
    public static UnsubscribeInfo? Parse(string? list, string? post)
    {
        if (string.IsNullOrWhiteSpace(list) || list.Length > 8000)
        {
            return null;
        }

        var links = new List<Uri>();
        UnsubscribeMail? mail = null;
        foreach (var item in Item().Matches(list).Take(MaxItems).Select(m => m.Groups[1].Value.Trim()))
        {
            if (item.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            {
                if (item.Length <= MaxLinkLength && Uri.TryCreate(item, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && !string.IsNullOrEmpty(uri.Host) && !item.Any(char.IsControl))
                {
                    links.Add(uri);
                }
            }
            else if (mail is null && item.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                mail = ParseMail(item["mailto:".Length..]);
            }
        }

        if (links.Count == 0 && mail is null)
        {
            return null;
        }

        var oneClick = links.Count > 0 && !string.IsNullOrWhiteSpace(post) && post.Contains(OneClickBody, StringComparison.OrdinalIgnoreCase);
        return new UnsubscribeInfo(links, mail, oneClick);
    }

    private static UnsubscribeMail? ParseMail(string rest)
    {
        var cut = rest.IndexOf('?', StringComparison.Ordinal);
        var address = Decode(cut < 0 ? rest : rest[..cut]);
        if (address is null || address.Length is 0 or > 254 || address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is ',' or ';' or '<' or '>' or '"')
            || address.Count(c => c == '@') != 1 || address.StartsWith('@') || address.EndsWith('@'))
        {
            return null;
        }

        string? subject = null;
        string? body = null;
        if (cut >= 0)
        {
            foreach (var pair in rest[(cut + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Take(8))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0)
                {
                    continue;
                }

                var key = pair[..eq];
                var value = Decode(pair[(eq + 1)..]);
                if (value is null)
                {
                    continue;
                }

                if (key.Equals("subject", StringComparison.OrdinalIgnoreCase) && !value.Any(char.IsControl) && value.Length <= 200)
                {
                    subject = value;
                }
                else if (key.Equals("body", StringComparison.OrdinalIgnoreCase) && value.Length <= 1000)
                {
                    body = new string([.. value.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t')]);
                }
            }
        }

        return new UnsubscribeMail(address, subject, body);
    }

    private static string? Decode(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    [GeneratedRegex("<([^<>]{1,8000})>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex Item();
}
