using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Sessions;

/// <summary>
/// Session life cycle: create (password encrypted), validate and extend (idle and absolute limits), end.
/// A session ends after <c>Session:IdleTimeout</c> without activity or <c>Session:MaxLifetime</c> after login;
/// "stay signed in" sessions use <c>Session:RememberMeLifetime</c> for both.
/// </summary>
public sealed class SessionService(
    ISessionStore store,
    ICredentialProtector protector,
    IOptions<Configuration.SessionLifetimeOptions> options,
    TimeProvider time)
{
    public Task<Session> CreateAsync(
        string address,
        string password,
        bool rememberMe,
        string? clientIp,
        CancellationToken cancellationToken,
        SessionDevice? device = null) =>
        AddAsync(address, protector.Protect(password), SessionSecretKind.Password, rememberMe, clientIp, cancellationToken, device);

    /// <summary>A sign-in that has passed the password and waits for the second factor: it opens nothing (<see cref="GetValidAsync"/> and <see cref="PeekAsync"/> do not see it).</summary>
    public Task<Session> CreatePendingAsync(string address, string password, bool rememberMe, string? clientIp, CancellationToken cancellationToken) =>
        AddAsync(address, protector.Protect(password), SessionSecretKind.PasswordAwaitingSecondFactor, rememberMe, clientIp, cancellationToken);

    /// <summary>The sign-in that waits for its second factor, for the cookie value; null when there is none, or it has run out.</summary>
    public async Task<Session?> PeekPendingAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (!SessionId.IsWellFormed(sessionId))
        {
            return null;
        }

        var session = await store.GetAsync(sessionId!, cancellationToken);
        if (session is not { Kind: SessionSecretKind.PasswordAwaitingSecondFactor })
        {
            return null;
        }

        if (IsExpired(session, time.GetUtcNow()))
        {
            await store.RemoveAsync(session.Id, cancellationToken);
            return null;
        }

        return session;
    }

    /// <summary>A session of the SSO mode: it keeps the tokens of the identity provider (encrypted) in place of a password.</summary>
    public Task<Session> CreateAsync(
        string address,
        OAuthTokens tokens,
        bool rememberMe,
        string? clientIp,
        CancellationToken cancellationToken,
        SessionDevice? device = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        return AddAsync(address, protector.Protect(tokens.Serialize()), SessionSecretKind.OAuth, rememberMe, clientIp, cancellationToken, device);
    }

    private async Task<Session> AddAsync(string address, ReadOnlyMemory<byte> secret, SessionSecretKind kind, bool rememberMe, string? clientIp, CancellationToken cancellationToken, SessionDevice? device = null)
    {
        var now = time.GetUtcNow();
        var session = new Session(
            SessionId.Create(),
            address,
            secret,
            CreatedAt: now,
            LastSeenAt: now,
            rememberMe,
            clientIp,
            kind,
            Device: device);

        await store.AddAsync(session, cancellationToken);
        return session;
    }

    /// <summary>
    /// Returns the live session for a cookie value and records the activity; null when the id is malformed,
    /// unknown or the session has expired (an expired session is removed on the spot).
    /// </summary>
    public async Task<Session?> GetValidAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (!SessionId.IsWellFormed(sessionId))
        {
            return null;
        }

        var session = await store.GetAsync(sessionId!, cancellationToken);
        if (session is null or { Kind: SessionSecretKind.PasswordAwaitingSecondFactor })
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (IsExpired(session, now))
        {
            await store.RemoveAsync(session.Id, cancellationToken);
            return null;
        }

        await store.TouchAsync(session.Id, now, cancellationToken);
        return session with { LastSeenAt = now };
    }

    /// <summary>
    /// Whether the session is still alive, and the session if so, without recording any activity: a long-lived connection (the
    /// real-time channel) must not keep a session from expiring. Null when it is unknown or expired.
    /// </summary>
    public async Task<Session?> PeekAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!SessionId.IsWellFormed(sessionId))
        {
            return null;
        }

        var session = await store.GetAsync(sessionId, cancellationToken);
        return session is null || session.Kind == SessionSecretKind.PasswordAwaitingSecondFactor || IsExpired(session, time.GetUtcNow()) ? null : session;
    }

    /// <summary>
    /// The secret the mail server is shown, in clear text, for opening a connection: the mailbox password, or the access token of an SSO session.
    /// Never log or return it.
    /// </summary>
    public string RevealPassword(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Kind == SessionSecretKind.OAuth ? RevealTokens(session).AccessToken : protector.Unprotect(session.ProtectedPassword);
    }

    /// <summary>The tokens of an SSO session, in clear text. Never log or return them.</summary>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The keys are gone.</exception>
    /// <exception cref="FormatException">The data is damaged.</exception>
    public OAuthTokens RevealTokens(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return OAuthTokens.Parse(protector.Unprotect(session.ProtectedPassword));
    }

    /// <summary>What a mail connection is opened with for this session (the password, or the SSO tokens).</summary>
    public MailCredentials ToMailCredentials(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Kind != SessionSecretKind.OAuth)
        {
            return new MailCredentials(session.Id, session.Address, RevealPassword(session), session.ClientIp);
        }

        var tokens = RevealTokens(session);
        return new MailCredentials(session.Id, session.Address, tokens.AccessToken, session.ClientIp, MailAuthKind.OAuth, tokens.RefreshToken, tokens.RefreshValidUntil, tokens.ChainId);
    }

    /// <summary>
    /// Connects an extra mailbox to a session (VIN-247): the password is encrypted like the main one and kept in the session only. Returns the account, or why not.
    /// </summary>
    public async Task<(AddAccountResult Result, SessionAccount? Account)> AddAccountAsync(Session session, string serverId, string login, string password, int maxAccounts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var account = new SessionAccount(
            "a" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)),
            serverId,
            login,
            protector.Protect(password),
            time.GetUtcNow());
        var result = await store.AddAccountAsync(session.Id, account, maxAccounts, cancellationToken);
        return (result, result == AddAccountResult.Added ? account : null);
    }

    /// <summary>Disconnects an extra mailbox; false when it is not there.</summary>
    public Task<bool> RemoveAccountAsync(string sessionId, string handle, CancellationToken cancellationToken) =>
        store.RemoveAccountAsync(sessionId, handle, cancellationToken);

    /// <summary>The key a web session's connection to an extra account goes by (the manager closes these together with the session's own).</summary>
    public static string AccountConnectionId(string sessionId, string handle) => sessionId + AccountConnectionSeparator + handle;

    /// <summary>Joins the id of a session and the handle of one of its accounts.</summary>
    public const char AccountConnectionSeparator = '#';

    /// <summary>What a mail connection to an extra account is opened with. The password is revealed here for the connection only; never log or return it.</summary>
    public MailCredentials ToAccountCredentials(Session session, SessionAccount account, MailRoute route)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(route);
        return new MailCredentials(AccountConnectionId(session.Id, account.Handle), account.Login, protector.Unprotect(account.ProtectedPassword), session.ClientIp, Route: route);
    }

    /// <summary>Keeps refreshed tokens in the session; false when the session is gone.</summary>
    public async Task<Session?> ReplaceTokensAsync(Session session, OAuthTokens tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tokens);
        var secret = protector.Protect(tokens.Serialize());
        return await store.ReplaceSecretAsync(session.Id, secret, cancellationToken)
            ? session with { ProtectedPassword = secret }
            : null;
    }

    /// <summary>The sessions of a mailbox, in no particular order.</summary>
    public async Task<IReadOnlyList<Session>> ListAsync(string address, CancellationToken cancellationToken) =>
        [.. (await store.ListForAddressAsync(address, cancellationToken)).Where(s => s.Kind != SessionSecretKind.PasswordAwaitingSecondFactor)];

    /// <summary>The mailboxes that have a session <paramref name="select"/> picks. Looks at the whole store and ends nothing (VIN-333).</summary>
    public async Task<IReadOnlyCollection<string>> FindMailboxesAsync(Func<Session, bool> select, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(select);
        var found = new HashSet<string>(StringComparer.Ordinal);
        _ = await store.RemoveWhereAsync(
            session =>
            {
                if (select(session))
                {
                    _ = found.Add(Vinette.Core.Mail.MailboxKey.Of(session.Address));
                }

                return false;
            },
            cancellationToken);
        return found;
    }

    /// <summary>
    /// Ends the sessions of a mailbox that <paramref name="select"/> picks and returns their ids (so that their mail connections can be let go).
    /// Only this mailbox's own entries are looked at.
    /// </summary>
    public async Task<IReadOnlyList<string>> EndSessionsAsync(string address, Func<Session, bool> select, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(select);
        var ended = new List<string>();
        foreach (var session in await store.ListForAddressAsync(address, cancellationToken))
        {
            if (select(session) && await store.RemoveAsync(session.Id, cancellationToken))
            {
                ended.Add(session.Id);
            }
        }

        return ended;
    }

    /// <summary>
    /// Whether the session keeps this password. One whose password cannot be read any more (the keys changed) counts as not holding it: it is of no
    /// use to anybody and is the first to go.
    /// </summary>
    public bool HoldsPassword(Session session, string password)
    {
        ArgumentNullException.ThrowIfNull(session);
        try
        {
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(RevealPassword(session)),
                System.Text.Encoding.UTF8.GetBytes(password));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    public Task EndAsync(string sessionId, CancellationToken cancellationToken) =>
        store.RemoveAsync(sessionId, cancellationToken);

    public Task<int> EndAllAsync(string address, CancellationToken cancellationToken) =>
        store.RemoveAllForAddressAsync(address, cancellationToken);

    /// <summary>Drops every expired session; run periodically so abandoned sessions do not pile up.</summary>
    public Task<int> RemoveExpiredAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        return store.RemoveWhereAsync(session => IsExpired(session, now), cancellationToken);
    }

    internal bool IsExpired(Session session, DateTimeOffset now)
    {
        if (session.Kind == SessionSecretKind.PasswordAwaitingSecondFactor)
        {
            return now - session.CreatedAt > TwoFactor.TwoFactorTickets.Lifetime;
        }

        var settings = options.Value;
        var idleLimit = session.RememberMe ? settings.RememberMeLifetime : settings.IdleTimeout;
        var absoluteLimit = session.RememberMe ? settings.RememberMeLifetime : settings.MaxLifetime;

        return now - session.LastSeenAt > idleLimit || now - session.CreatedAt > absoluteLimit;
    }
}
