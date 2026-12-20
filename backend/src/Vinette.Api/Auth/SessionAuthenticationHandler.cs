using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Oidc;
using Vinette.Api.Sessions;
using Vinette.Api.Tokens;
using Vinette.Core.Sessions;

namespace Vinette.Api.Auth;

public static class SessionAuth
{
    public const string Scheme = "VinetteSession";

    private const string SessionItemKey = "Vinette.Session";

    /// <summary>The session of the authenticated request (for opening the user's mail connection); null when anonymous.</summary>
    public static Session? GetSession(this HttpContext context) =>
        context.Items.TryGetValue(SessionItemKey, out var value) ? value as Session : null;

    internal static void SetSession(HttpContext context, Session session) => context.Items[SessionItemKey] = session;

    /// <summary>Cookie-session authentication; every endpoint requires it unless marked AllowAnonymous.</summary>
    public static IServiceCollection AddVinetteAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var builder = services.AddAuthentication(Scheme)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(Scheme, configureOptions: null);

        // The identity provider's scheme exists only in the SSO mode: a handler that is always there would answer for its paths and fail to start without settings.
        if (Oidc.OidcServices.ReadOptions(configuration).Mode == AuthMode.Oidc)
        {
            _ = builder.AddVinetteOidc(Oidc.OidcServices.ReadOptions(configuration));
        }

        services.AddAuthorization(options =>
            options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        return services;
    }
}

/// <summary>
/// Authenticates a request by its session cookie. The principal carries only the mailbox address; the password
/// stays in the session store (see <see cref="SessionAuth.GetSession"/>). Failures answer with problem+json, never a redirect.
/// </summary>
public sealed class SessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SessionService sessions,
    IProblemDetailsService problemDetails,
    AppTokenService tokens,
    OidcSessionRefresher? refresher = null)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var session = await sessions.GetValidAsync(SessionCookie.Read(Request), Context.RequestAborted);
        if (session is not null && refresher is not null)
        {
            // SSO mode: the access token the mail connection will be opened with is made fresh here, before anything reads it.
            session = await refresher.EnsureFreshAsync(session, Context.RequestAborted);
        }

        if (session is null)
        {
            return await TryTokenAsync();
        }

        SessionAuth.SetSession(Context, session);
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, session.Address)],
            SessionAuth.Scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SessionAuth.Scheme));
    }

    /// <summary>
    /// A token for scripts (VIN-234): only when the request carries no live session cookie, and only as <c>Authorization: Bearer vnt_…</c>. It authenticates as the mailbox, with a stand-in
    /// session that opens the mailbox, and marks the request (<see cref="AppTokenAuth"/>) so that the CSRF check (no cookie, nothing to forge) and the scope check apply to it.
    /// </summary>
    private async Task<AuthenticateResult> TryTokenAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!tokens.Enabled || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var ip = Context.Connection.RemoteIpAddress?.ToString();
        var blocked = await tokens.CheckBlockedAsync(ip, Context.RequestAborted);
        if (!blocked.Allowed)
        {
            AppTokenAuth.MarkRateLimited(Context, blocked.RetryAfterSeconds);
            return AuthenticateResult.NoResult();
        }

        var presented = await tokens.AuthenticateAsync(header["Bearer ".Length..].Trim(), ip, Context.RequestAborted);
        if (presented is null)
        {
            var failure = await tokens.AllowFailureAsync(ip, Context.RequestAborted);
            if (!failure.Allowed)
            {
                AppTokenAuth.MarkRateLimited(Context, failure.RetryAfterSeconds);
            }

            return AuthenticateResult.NoResult();
        }

        AppTokenAuth.Set(Context, presented);
        SessionAuth.SetSession(Context, presented.Session);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, presented.Record.Address)], SessionAuth.Scheme);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SessionAuth.Scheme));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (AppTokenAuth.IsRateLimited(Context))
        {
            Response.Headers.RetryAfter = AppTokenAuth.RetryAfterOf(Context).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await WriteProblemAsync(StatusCodes.Status429TooManyRequests, "Too many wrong tokens. Try again in a minute.", ErrorCodes.TokenRateLimited);
            return;
        }

        // A cookie that no longer maps to a live session is useless: tell the browser to drop it.
        if (SessionCookie.Read(Request) is not null)
        {
            SessionCookie.Clear(Response);
        }

        await WriteProblemAsync(StatusCodes.Status401Unauthorized, "Sign in required.", ErrorCodes.Unauthorized);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        WriteProblemAsync(StatusCodes.Status403Forbidden, "Access denied.", ErrorCodes.Forbidden);

    private async Task WriteProblemAsync(int status, string title, string code)
    {
        Response.StatusCode = status;
        await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = Context,
            ProblemDetails =
            {
                Status = status,
                Title = title,
                Extensions = { ["code"] = code },
            },
        });
    }
}
