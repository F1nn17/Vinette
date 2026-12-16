namespace Vinette.Core.Mail;

/// <summary>
/// The one way a mailbox's name becomes the key of everything kept for it (settings, uploaded files, the queue of scheduled messages, suggestions, locks,
/// connections): the login with the letters A-Z made lower case and nothing else touched, compared byte for byte (HAI-1154 S4). Unicode case folding is
/// deliberately not used: it makes different logins one (<c>alıce</c> with a dotless i and <c>alice</c>, the Kelvin sign and <c>k</c>), and a store that
/// treats two accounts as one shows one the other's files. A mail server that tells <c>Bob</c> from <c>bob</c> is a different matter: with
/// <see cref="CaseSensitive"/> (<c>Imap:CaseSensitiveLogins</c>) the case is kept and they are two mailboxes here too.
/// </summary>
public static class MailboxKey
{
    /// <summary>Set once at start from <c>Imap:CaseSensitiveLogins</c>: whether the mail server tells logins apart by case.</summary>
    public static bool CaseSensitive { get; set; }

    /// <summary>The key for <paramref name="login"/>. Idempotent: the key of a key is itself.</summary>
    public static string Of(string login) => Of(login, CaseSensitive);

    /// <summary>The key for <paramref name="login"/> with the case rule given (for tests; the application uses <see cref="CaseSensitive"/>).</summary>
    public static string Of(string login, bool caseSensitive)
    {
        ArgumentNullException.ThrowIfNull(login);
        var trimmed = login.Trim();
        return caseSensitive || !HasUpperAscii(trimmed) ? trimmed : string.Create(trimmed.Length, trimmed, static (span, text) =>
        {
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c;
            }
        });
    }

    /// <summary>Whether two logins are one mailbox.</summary>
    public static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(Of(a), Of(b), StringComparison.Ordinal);

    private static bool HasUpperAscii(string text)
    {
        foreach (var c in text)
        {
            if (c is >= 'A' and <= 'Z')
            {
                return true;
            }
        }

        return false;
    }
}
