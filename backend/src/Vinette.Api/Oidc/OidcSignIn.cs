using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Oidc;

/// <summary>
/// The end of the sign-in through the identity provider: what the OpenID Connect handler has checked (state, nonce, PKCE, the signature and the audience of the identity
/// token) becomes a session of the SSO kind. The mail server is asked once whether it takes the access token, so that a person it does not know
/// is told so here and not by every screen afterwards.
/// </summary>
internal static partial class OidcSignIn
{
    /// <summary>The sign-in screen; <c>?sso=</c> says why the person is back (see the web client).</summary>
    internal const string FailedLocation = "/login?sso=failed";
    internal const string DeniedLocation = "/login?sso=denied";
    internal const string UnavailableLocation = "/login?sso=unavailable";

    internal const string RefreshExpiresInKey = "vinette.refresh_expires_in";

    internal static async Task CompleteAsync(TicketReceivedContext context)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Vinette.Api.Auth.Oidc");
        var options = services.GetRequiredService<IOptions<AuthOptions>>().Value.Oidc;
        var time = services.GetRequiredService<TimeProvider>();
        context.HandleResponse(); // from here the answer is ours: a redirect to the web client, never the handler's own sign-in

        var address = MailboxOf(context.Principal, options.MailboxClaim);
        var properties = context.Properties;
        var access = properties?.GetTokenValue("access_token");
        if (address is null || properties is null || string.IsNullOrEmpty(access))
        {
            NoMailbox(logger, options.MailboxClaim);
            http.Response.Redirect(FailedLocation);
            return;
        }

        var now = time.GetUtcNow();
        var expiresAt = DateTimeOffset.TryParse(properties.GetTokenValue("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : now + TimeSpan.FromMinutes(5);
        var refresh = properties.GetTokenValue("refresh_token");
        var refreshLifetime = properties.Items.TryGetValue(RefreshExpiresInKey, out var given)
            && long.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, 10L * 365 * 24 * 3600))
            : options.RefreshTokenLifetime;
        var tokens = new OAuthTokens(access, string.IsNullOrEmpty(refresh) ? null : refresh, expiresAt, string.IsNullOrEmpty(refresh) ? null : now + refreshLifetime);

        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        var client = new ClientInfo(clientIp, userAgent.Length > 256 ? userAgent[..256] : userAgent);
        var result = await services.GetRequiredService<IAuthenticator>()
            .AuthenticateAsync(new LoginRequest(address, access, MailAuthKind.OAuth), client, http.RequestAborted);
        switch (result.Outcome)
        {
            case AuthenticationOutcome.InvalidCredentials:
                MailServerRefused(logger, address, clientIp);
                http.Response.Redirect(DeniedLocation);
                return;
            case AuthenticationOutcome.ServerUnavailable:
                MailServerUnavailable(logger, address, result.Diagnostic);
                http.Response.Redirect(UnavailableLocation);
                return;
        }

        var sessions = services.GetRequiredService<SessionService>();
        var previous = SessionCookie.Read(http.Request);
        if (previous is not null)
        {
            await sessions.EndAsync(previous, http.RequestAborted); // a new id on every sign-in: no session fixation
        }

        var session = await sessions.CreateAsync(address, tokens, rememberMe: false, clientIp, http.RequestAborted);
        SessionCookie.Write(http.Response, session.Id, rememberMe: false, services.GetRequiredService<IOptions<SessionLifetimeOptions>>().Value, time);
        SignedIn(logger, address, clientIp);
        http.Response.Redirect(properties.RedirectUri is { Length: > 0 } target && target.StartsWith('/') && !target.StartsWith("//", StringComparison.Ordinal) ? target : "/");
    }

    /// <summary>
    /// The identity token's signature, checked here. The OpenID Connect handler does not check it when the token comes straight from the token endpoint
    /// (the specification lets TLS stand for it), so a token with <c>alg=none</c>, or one a hostile network path put together, would be taken.
    /// Vinette wants the signature, from the provider's published keys, whatever the channel (ADR-0012).
    /// </summary>
    internal static async Task RequireSignatureAsync(TokenValidatedContext context)
    {
        var services = context.HttpContext.RequestServices;
        var connect = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcServices.Scheme);
        var idToken = context.TokenEndpointResponse?.IdToken;
        if (string.IsNullOrEmpty(idToken) || connect.ConfigurationManager is null)
        {
            context.Fail("The identity token is missing.");
            return;
        }

        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        for (var attempt = 0; ; attempt++)
        {
            var configuration = await connect.ConfigurationManager.GetConfigurationAsync(context.HttpContext.RequestAborted);
            var parameters = connect.TokenValidationParameters.Clone();
            parameters.RequireSignedTokens = true;
            parameters.ValidateIssuerSigningKey = true;
            parameters.IssuerSigningKeys = configuration.SigningKeys;
            parameters.ValidIssuer = configuration.Issuer;
            parameters.ValidAudience = connect.ClientId;
            parameters.ValidAlgorithms = ["RS256", "RS384", "RS512", "ES256", "ES384", "ES512", "PS256", "PS384", "PS512"]; // never "none", never a shared-secret algorithm
            var result = await handler.ValidateTokenAsync(idToken, parameters);
            if (result.IsValid)
            {
                return;
            }

            if (attempt == 0 && result.Exception is Microsoft.IdentityModel.Tokens.SecurityTokenSignatureKeyNotFoundException)
            {
                connect.ConfigurationManager.RequestRefresh(); // the provider may have rotated its keys since they were read
                continue;
            }

            context.Fail("The identity token's signature is not valid.");
            return;
        }
    }

    internal static Task FailedAsync(RemoteFailureContext context)
    {
        // The reason (a state that does not match, the person said no at the provider) is the provider's text: logged as a type, not shown or kept.
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Vinette.Api.Auth.Oidc");
        SignInFailed(logger, context.Failure?.GetType().Name ?? "unknown");
        context.HandleResponse();
        context.Response.Redirect(FailedLocation);
        return Task.CompletedTask;
    }

    /// <summary>The mailbox address from the identity token: present, one line, a plausible length. Null otherwise.</summary>
    internal static string? MailboxOf(System.Security.Claims.ClaimsPrincipal? principal, string claim)
    {
        var value = principal?.FindFirst(claim)?.Value?.Trim();
        return string.IsNullOrEmpty(value) || value.Length > 254 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ? null : value;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in through the identity provider has no mailbox address (claim {Claim}) or no access token")]
    private static partial void NoMailbox(ILogger logger, string claim);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The mail server does not take the token of {Address} from {ClientIp}")]
    private static partial void MailServerRefused(ILogger logger, string address, string? clientIp);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail server unavailable during the sign-in of {Address}: {Diagnostic}")]
    private static partial void MailServerUnavailable(ILogger logger, string address, string? diagnostic);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in through the identity provider failed ({Reason})")]
    private static partial void SignInFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Address} signed in through the identity provider from {ClientIp}")]
    private static partial void SignedIn(ILogger logger, string address, string? clientIp);
}
