namespace Vinette.Core.Mail;

/// <summary>How the mail server is shown who the user is.</summary>
public enum MailAuthKind
{
    /// <summary>Address and password (LOGIN, PLAIN).</summary>
    Password,

    /// <summary>The access token of the identity provider (OAUTHBEARER, or XOAUTH2 when the server has no other).</summary>
    OAuth,
}

/// <summary>
/// What is needed to act on a mailbox on behalf of a signed-in user. <see cref="SessionId"/> ties the mail connection
/// to the web session; <see cref="ClientIp"/> is the client address at sign-in, passed to the mail server for its logs.
/// <see cref="Password"/> is the secret the server is shown: the decrypted password, or the access token when <see cref="Kind"/> is
/// <see cref="MailAuthKind.OAuth"/>. It must not outlive the call (never logged, see <see cref="ToString"/>).
/// </summary>
/// <param name="RefreshToken">SSO mode: what a new access token is asked with, for work that outlives the access token (a scheduled message).</param>
/// <param name="RefreshValidUntil">SSO mode: when the refresh token is known to stop working; null when unknown.</param>
/// <param name="Route">An extra account (VIN-247): the servers it is on. Null for the mailbox the user signed in with, which uses the servers of the configuration.</param>
/// <param name="RefreshChainId">SSO mode: the refresh chain that holds the refresh token (ADR-0015); work that outlives the access token refers to it instead of copying the token.</param>
public sealed record MailCredentials(
    string SessionId,
    string Address,
    string Password,
    string? ClientIp = null,
    MailAuthKind Kind = MailAuthKind.Password,
    string? RefreshToken = null,
    DateTimeOffset? RefreshValidUntil = null,
    string? RefreshChainId = null,
    MailRoute? Route = null)
{
    /// <summary>
    /// The key of everything Vinette keeps for this mailbox (settings, files, limits, connections): the login for the mailbox the user signed in with; for an extra
    /// account the login and the id of its server, joined by U+001F, which no login of the primary mailbox contains (a mail server does not take control characters
    /// in a login), so two accounts can never share what is kept for them (ADR-0028).
    /// </summary>
    public string Key => Route is null ? MailboxKey.Of(Address) : MailboxKey.Of(Address) + KeySeparator + Route.ServerId;

    /// <summary>The login in a <see cref="Key"/> (the whole key for the mailbox the user signed in with).</summary>
    public static string LoginOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var at = key.IndexOf(KeySeparator, StringComparison.Ordinal);
        return at < 0 ? key : key[..at];
    }

    /// <summary>The character between the login and the server id in <see cref="Key"/>.</summary>
    public const char KeySeparator = '\u001F';

    /// <summary>Redacted: the session id is a bearer secret and the generated ToString of a record would print the password.</summary>
    public override string ToString() => $"MailCredentials {{ Address = {Address}, SessionId = ***, Password = *** }}";
}
