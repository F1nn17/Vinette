using System.Security.Cryptography;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Oidc;

/// <summary>
/// Keeps the access token of an SSO session fresh (ADR-0012): before the session is used, a token that has less than a minute left is replaced with
/// one asked for with the refresh token. A refusal by the provider ends the session, as a password the mail server refuses does. Instances that share
/// the sessions refresh one at a time (a provider that rotates refresh tokens would refuse the second of two refreshes).
/// </summary>
public sealed partial class OidcSessionRefresher(
    SessionService sessions,
    IOidcTokenClient client,
    IRefreshChains chains,
    RefreshTurns turns,
    IMailGateway mail,
    TimeProvider time,
    ILogger<OidcSessionRefresher> logger)
{
    /// <summary>A token with less than this left is replaced.</summary>
    internal static readonly TimeSpan Skew = TimeSpan.FromSeconds(60);

    /// <returns>The session with fresh tokens; null when it cannot go on (the provider refused, or the data is gone) and has been ended.</returns>
    /// <exception cref="IdentityProviderUnavailableException">The provider cannot be reached and the access token has run out.</exception>
    public async Task<Session?> EnsureFreshAsync(Session session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Kind != SessionSecretKind.OAuth)
        {
            return session;
        }

        if (!TryReveal(session, out var tokens))
        {
            await EndAsync(session, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (tokens.AccessExpiresAt - time.GetUtcNow() > Skew)
        {
            return session;
        }

        // Sessions of one sign-in, and the scheduled messages put in it, share one refresh chain (ADR-0015): they take turns on its id.
        await using var turn = await turns.EnterAsync(tokens.ChainId ?? session.Id, cancellationToken).ConfigureAwait(false);

        // Another request (or instance) may have refreshed while this one waited: look again at what is stored now.
        var current = await sessions.PeekAsync(session.Id, cancellationToken).ConfigureAwait(false);
        if (current is null || !TryReveal(current, out tokens))
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (tokens.AccessExpiresAt - now > Skew)
        {
            return current;
        }

        var refreshToken = tokens.RefreshToken;
        RefreshGrant? grant = null;
        if (tokens.ChainId is not null)
        {
            grant = await chains.ReadAsync(tokens.ChainId, cancellationToken).ConfigureAwait(false);
            refreshToken = grant?.RefreshToken;
        }

        if (refreshToken is null)
        {
            // No refresh token (the provider was not asked for offline access, or the chain ran out): the session lasts as long as the access token.
            if (tokens.AccessExpiresAt > now)
            {
                return current;
            }

            await EndAsync(current, cancellationToken).ConfigureAwait(false);
            return null;
        }

        try
        {
            // The provider's answer is only worth keeping while the lock is ours: after a stall another holder may have refreshed too, and with a
            // rotating refresh token the two would cancel each other (ADR-0014). So the call ends when the lock is lost, and nothing is stored without asking.
            using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Lost);
            OAuthTokens fresh;
            try
            {
                fresh = await client.RefreshAsync(refreshToken, grant?.ValidUntil ?? tokens.RefreshValidUntil, work.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (turn.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new SharedState.SharedStateUnavailableException("The refresh lock was lost.");
            }

            await turn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
            if (tokens.ChainId is not null)
            {
                // The chain keeps the new refresh token (the provider may have replaced it); the session keeps only the access token.
                if (!await chains.WriteAsync(tokens.ChainId, new RefreshGrant(fresh.RefreshToken ?? refreshToken, fresh.RefreshValidUntil ?? grant!.ValidUntil), cancellationToken).ConfigureAwait(false))
                {
                    // The chain was ended while the provider was asked (signed out, signed out everywhere): it is not brought back (ADR-0017).
                    await EndAsync(current, cancellationToken).ConfigureAwait(false);
                    return null;
                }

                fresh = fresh with { RefreshToken = null, ChainId = tokens.ChainId };
            }

            fresh = fresh with { IdToken = fresh.IdToken ?? tokens.IdToken }; // the hint for signing out outlives the access token
            var stored = await sessions.ReplaceTokensAsync(current, fresh, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                return null; // signed out meanwhile
            }

            Refreshed(logger, current.Address);
            return stored;
        }
        catch (TokenRefreshRejectedException)
        {
            RefreshRefused(logger, current.Address);
            if (tokens.ChainId is not null)
            {
                // Still under the turn; only the grant that was refused is removed, and only while the turn is ours (ADR-0017).
                await turn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
                if ((await chains.ReadAsync(tokens.ChainId, cancellationToken).ConfigureAwait(false))?.RefreshToken == refreshToken)
                {
                    await chains.DeleteAsync(tokens.ChainId, cancellationToken).ConfigureAwait(false);
                }
            }

            await EndAsync(current, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (IdentityProviderUnavailableException exception) when (tokens.AccessExpiresAt > now)
        {
            // The token still works: the provider's trouble is not the user's.
            ProviderUnavailable(logger, current.Address, exception.Message);
            return current;
        }
    }

    private bool TryReveal(Session session, out OAuthTokens tokens)
    {
        try
        {
            tokens = sessions.RevealTokens(session);
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            tokens = null!;
            return false; // the keys changed, or the data is damaged: nobody can use this session
        }
    }

    private async Task EndAsync(Session session, CancellationToken cancellationToken)
    {
        await sessions.EndAsync(session.Id, cancellationToken).ConfigureAwait(false);
        await mail.ReleaseAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The access token of {Address} was renewed")]
    private static partial void Refreshed(ILogger logger, string address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The identity provider refused the refresh token of {Address}: the session is ended")]
    private static partial void RefreshRefused(ILogger logger, string address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The identity provider could not renew the token of {Address} ({Reason}); the current token is still good")]
    private static partial void ProviderUnavailable(ILogger logger, string address, string reason);
}
