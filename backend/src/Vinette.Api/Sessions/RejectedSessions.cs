using System.Security.Cryptography;
using Vinette.Api.Audit;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Sessions;

/// <summary>
/// Ends the sessions whose password or token the mail server no longer takes: the mailbox was disabled or its password changed (VIN-319). Used when a request finds it out
/// and when the watching connection does, which needs no request from the person.
/// </summary>
public sealed partial class RejectedSessions(SessionService sessions, IMailGateway gateway, IAuditLog audit, TimeProvider time, ILogger<RejectedSessions> logger)
{
    /// <summary>A token this close to its end is refused for being old, not because the mailbox is closed.</summary>
    internal static readonly TimeSpan TokenMargin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The mail server refused <paramref name="refused"/>, which the session <paramref name="sessionId"/> gave to a watching connection. Ends the sessions when the session
    /// still keeps the same password or a token that has not run out; returns the ids that ended. A session that has other credentials by now stays.
    /// </summary>
    public async Task<IReadOnlyCollection<string>> EndIfStillKeptAsync(string sessionId, MailCredentials refused, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refused);
        if (await sessions.PeekAsync(sessionId, cancellationToken).ConfigureAwait(false) is not { } session || !StillKeeps(session, refused.Password))
        {
            return [];
        }

        LogRefused(logger, session.Address);
        return await EndAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the session and, with it, every other session of the mailbox that keeps the same password (a copy of the cookie on another device, another browser): they are
    /// as dead, and none of them is tried against the mail server again. Their mail connections are let go. Returns the ids that ended.
    /// </summary>
    public async Task<IReadOnlyCollection<string>> EndAsync(string sessionId, CancellationToken cancellationToken)
    {
        var ended = new HashSet<string>(StringComparer.Ordinal) { sessionId };
        if (await sessions.PeekAsync(sessionId, cancellationToken).ConfigureAwait(false) is { } current)
        {
            string? password = null;
            try
            {
                password = sessions.RevealPassword(current);
            }
            catch (CryptographicException)
            {
                // the keys changed: nothing to compare, only this session goes
            }

            if (password is not null)
            {
                ended.UnionWith(await sessions.EndSessionsAsync(current.Address, s => sessions.HoldsPassword(s, password), cancellationToken).ConfigureAwait(false));
            }

            audit.Record(new AuditEvent("auth.session_revoked", "ended", current.Address, current.ClientIp, new Dictionary<string, string>
            {
                ["sessionsEnded"] = ended.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
        }

        await sessions.EndAsync(sessionId, cancellationToken).ConfigureAwait(false);
        foreach (var id in ended)
        {
            await gateway.ReleaseAsync(id, cancellationToken).ConfigureAwait(false);
        }

        return ended;
    }

    private bool StillKeeps(Session session, string password)
    {
        try
        {
            if (session.Kind == SessionSecretKind.OAuth)
            {
                var tokens = sessions.RevealTokens(session);
                return string.Equals(tokens.AccessToken, password, StringComparison.Ordinal) && tokens.AccessExpiresAt - time.GetUtcNow() > TokenMargin;
            }

            return sessions.HoldsPassword(session, password);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The mail server no longer takes the saved sign-in of {Address}: the sessions are ended")]
    private static partial void LogRefused(ILogger logger, string address);
}
