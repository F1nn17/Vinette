using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Vinette.Api.Sessions;
using Vinette.Core.Sessions;

namespace Vinette.Api.Oidc;

/// <summary>Signing out at the identity provider too (<c>Auth:Oidc:EndProviderSession</c>, RP-Initiated Logout 1.0).</summary>
internal static partial class OidcLogout
{
    /// <summary>
    /// The provider's sign-out address with the identity token as a hint and the sign-in screen as the place to return to; null when the provider has no
    /// such address, the session has no identity token (it began before it was kept), or the provider cannot be asked. Signing out here goes on regardless.
    /// </summary>
    internal static async Task<string?> BuildUrlAsync(HttpContext http, SessionService sessions, Session session, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Vinette.Api.Auth.Oidc");
        try
        {
            var idToken = sessions.RevealTokens(session).IdToken;
            var connect = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcServices.Scheme);
            if (string.IsNullOrEmpty(idToken) || connect.ConfigurationManager is null)
            {
                return null;
            }

            var configuration = await connect.ConfigurationManager.GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
            if (!Uri.TryCreate(configuration.EndSessionEndpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp)
            {
                NoEndSessionEndpoint(logger);
                return null;
            }

            var back = $"{http.Request.Scheme}://{http.Request.Host}/login";
            var query = new Dictionary<string, string?>
            {
                ["id_token_hint"] = idToken,
                ["post_logout_redirect_uri"] = back,
                ["client_id"] = connect.ClientId,
            };
            return QueryHelpers.AddQueryString(endpoint.AbsoluteUri, query);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException or HttpRequestException)
        {
            ProviderLogoutSkipped(logger, exception.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The refresh chain of the sessions that end ends with them, unless a scheduled message of the mailbox still waits on it (ADR-0015): that message must
    /// go out after the person has left, and it needs the chain for that.
    /// </summary>
    internal static async Task ReleaseChainsAsync(HttpContext http, string mailbox, IEnumerable<string> chainIds, CancellationToken cancellationToken)
    {
        var chains = http.RequestServices.GetService<IRefreshChains>();
        var ids = chainIds.Distinct(StringComparer.Ordinal).ToList();
        if (chains is null || ids.Count == 0)
        {
            return;
        }

        var waiting = http.RequestServices.GetRequiredService<Vinette.Core.Scheduling.IScheduledMailStore>();
        var turns = http.RequestServices.GetRequiredService<RefreshTurns>();
        foreach (var id in ids)
        {
            // Under the turn of the chain, the same one a scheduled message takes to refer to it: a message put in the queue between the look and the
            // removal is not possible, and a refresh that is under way finishes before the chain goes (ADR-0017).
            await using var turn = await turns.EnterAsync(id, cancellationToken).ConfigureAwait(false);
            var used = (await waiting.ListAsync(mailbox, cancellationToken).ConfigureAwait(false))
                .Any(m => m.ChainId == id && m.State != Vinette.Core.Scheduling.ScheduledState.Failed);
            if (!used)
            {
                await turn.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
                await chains.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The chain of a session, if it has one and the keys can still read it.</summary>
    internal static string? ChainOf(SessionService sessions, Session session)
    {
        try
        {
            return session.Kind == SessionSecretKind.OAuth ? sessions.RevealTokens(session).ChainId : null;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth:Oidc:EndProviderSession is on, but the provider publishes no usable end_session_endpoint")]
    private static partial void NoEndSessionEndpoint(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The provider's sign-out address could not be built ({Reason}); signed out here only")]
    private static partial void ProviderLogoutSkipped(ILogger logger, string reason);
}
