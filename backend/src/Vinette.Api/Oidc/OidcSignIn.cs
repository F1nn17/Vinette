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
    internal const string UnverifiedLocation = "/login?sso=unverified";
    internal const string SubjectMismatchLocation = "/login?sso=subjectMismatch";
    internal const string AssuranceLocation = "/login?sso=assurance";
    internal const string ResetLocation = "/login?sso=reset";
    internal const string StaleLocation = "/login?sso=stale";

    /// <summary>The reasons written to the audit log (VIN-308).</summary>
    internal const string SubjectMismatchReason = "oidc_subject_mismatch";
    internal const string AssuranceReason = "oidc_assurance_insufficient";
    internal const string StaleReason = "oidc_authentication_too_old";

    /// <summary>How far the clocks of the provider and of Vinette may differ when <c>auth_time</c> is judged.</summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>The signatures taken from the provider: never "none", never a shared-secret algorithm.</summary>
    internal static readonly string[] SignatureAlgorithms = ["RS256", "RS384", "RS512", "ES256", "ES384", "ES512", "PS256", "PS384", "PS512"];

    internal const string RefreshExpiresInKey = "vinette.refresh_expires_in";

    internal static async Task CompleteAsync(TicketReceivedContext context)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Vinette.Api.Auth.Oidc");
        var options = services.GetRequiredService<IOptions<AuthOptions>>().Value.Oidc;
        var audit = services.GetRequiredService<Vinette.Api.Audit.IAuditLog>();
        var ip = http.Connection.RemoteIpAddress?.ToString();
        context.HandleResponse(); // from here the answer is ours: a redirect to the web client, never the handler's own sign-in

        var address = MailboxOf(context.Principal, options.MailboxClaim);
        var properties = context.Properties;
        var access = properties?.GetTokenValue("access_token");
        if (address is null || properties is null || string.IsNullOrEmpty(access))
        {
            NoMailbox(logger, options.MailboxClaim);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "failed", null, ip, new Dictionary<string, string> { ["reason"] = "no_mailbox" }));
            http.Response.Redirect(FailedLocation);
            return;
        }

        var attempt = new Attempt(http, logger, audit, options, address, context.Principal?.FindFirst("sub")?.Value ?? "unknown", ip);
        var idToken = ReadIdToken(properties.GetTokenValue("id_token"));
        if (!ClaimsAccepted(attempt, context.Principal, idToken) || !SubjectNamed(attempt, idToken?.Issuer))
        {
            return;
        }

        var time = services.GetRequiredService<TimeProvider>();
        var now = time.GetUtcNow();
        var expiresAt = DateTimeOffset.TryParse(properties.GetTokenValue("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : now + TimeSpan.FromMinutes(5);
        var refresh = properties.GetTokenValue("refresh_token");
        var validUntil = now + RefreshLifetime(properties, options);

        var userAgent = http.Request.Headers.UserAgent.ToString();

        // The mailbox is tied to the person only after the mail server has taken the token, so that a person it refuses ties nothing.
        if (!await MailServerAcceptsAsync(attempt, access, userAgent) || !await BoundToPersonAsync(attempt, idToken!.Issuer, now))
        {
            return;
        }

        await StartSessionAsync(attempt, userAgent, new OAuthGrant(access, expiresAt, refresh, validUntil, properties.GetTokenValue("id_token")));
        http.Response.Redirect(properties.RedirectUri is { Length: > 0 } target && target.StartsWith('/') && !target.StartsWith("//", StringComparison.Ordinal) ? target : "/");
    }

    /// <summary>One sign-in that names a mailbox: who it is for and where its refusals are written.</summary>
    private sealed record Attempt(HttpContext Http, ILogger Logger, Vinette.Api.Audit.IAuditLog Audit, OidcOptions Options, string Address, string Subject, string? Ip)
    {
        /// <summary>No session: the reason goes to the audit log, with the subject for a refusal of the person, and the browser to <paramref name="location"/>.</summary>
        public void Refuse(string location, string outcome, string? reason, bool withSubject = false)
        {
            Dictionary<string, string>? details = null;
            if (reason is not null)
            {
                details = new Dictionary<string, string> { ["reason"] = reason };
                if (withSubject)
                {
                    details["subject"] = Subject;
                }
            }

            Audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", outcome, Address, Ip, details));
            Http.Response.Redirect(location);
        }
    }

    /// <summary>What the provider handed out at the end of the sign-in.</summary>
    private sealed record OAuthGrant(string Access, DateTimeOffset ExpiresAt, string? Refresh, DateTimeOffset RefreshValidUntil, string? IdToken);

    /// <summary>Whether the claims of the tokens let this person in: a verified address of an allowed domain, proved strongly and recently enough.</summary>
    private static bool ClaimsAccepted(Attempt attempt, System.Security.Claims.ClaimsPrincipal? principal, Microsoft.IdentityModel.JsonWebTokens.JsonWebToken? idToken)
    {
        // The address names the mailbox, and the mail server trusts the same claim: it must be one the person cannot have written themselves (VIN-178).
        if (VerifiedEmailRequired(attempt.Options) && !IsTrue(principal?.FindFirst("email_verified")?.Value))
        {
            EmailNotVerified(attempt.Logger, attempt.Subject);
            attempt.Refuse(UnverifiedLocation, "refused", "email_not_verified", withSubject: true);
            return false;
        }

        if (!DomainAllowed(attempt.Address, attempt.Options))
        {
            DomainNotAllowed(attempt.Logger, attempt.Subject);
            attempt.Refuse(DeniedLocation, "refused", "domain_not_allowed", withSubject: true);
            return false;
        }

        // How the person proved who they are (VIN-308): when the administrator names the levels or methods that count, a token without one of them does not sign in.
        if (!AssuranceMet(idToken?.Claims, attempt.Options))
        {
            AssuranceInsufficient(attempt.Logger, attempt.Subject);
            attempt.Refuse(AssuranceLocation, "refused", AssuranceReason, withSubject: true);
            return false;
        }

        // How long ago the person proved who they are (VIN-318): with the hardened profile it must be recent; max_age asked the provider for that, and this checks it did.
        var services = attempt.Http.RequestServices;
        var hardening = services.GetRequiredService<IOptions<HardeningOptions>>().Value;
        if (hardening.Enabled && !AuthenticationFresh(idToken?.Claims, services.GetRequiredService<TimeProvider>().GetUtcNow(), hardening.MaxAuthenticationAge))
        {
            AuthenticationStale(attempt.Logger, attempt.Subject);
            attempt.Refuse(StaleLocation, "refused", StaleReason, withSubject: true);
            return false;
        }

        return true;
    }

    /// <summary>Whether the token says which person of which provider this is, in a size that can be kept.</summary>
    private static bool SubjectNamed(Attempt attempt, string? issuer)
    {
        if (string.IsNullOrEmpty(issuer) || attempt.Subject == "unknown" || issuer.Length > 512 || attempt.Subject.Length > 512)
        {
            NoSubject(attempt.Logger);
            attempt.Refuse(FailedLocation, "failed", "no_subject");
            return false;
        }

        return true;
    }

    /// <summary>How long the refresh token is good for: what the provider said, at most ten years, else the configured time.</summary>
    private static TimeSpan RefreshLifetime(AuthenticationProperties properties, OidcOptions options) =>
        properties.Items.TryGetValue(RefreshExpiresInKey, out var given)
        && long.TryParse(given, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, 10L * 365 * 24 * 3600))
            : options.RefreshTokenLifetime;

    private static ClientInfo ClientOf(string? ip, string userAgent) => new(ip, userAgent.Length > 256 ? userAgent[..256] : userAgent);

    private static async Task<bool> MailServerAcceptsAsync(Attempt attempt, string access, string userAgent)
    {
        var http = attempt.Http;
        var result = await http.RequestServices.GetRequiredService<IAuthenticator>()
            .AuthenticateAsync(new LoginRequest(attempt.Address, access, MailAuthKind.OAuth), ClientOf(attempt.Ip, userAgent), http.RequestAborted);
        switch (result.Outcome)
        {
            case AuthenticationOutcome.InvalidCredentials:
                MailServerRefused(attempt.Logger, attempt.Address, attempt.Ip);
                attempt.Refuse(DeniedLocation, "refused", "mail_server_refused", withSubject: true);
                return false;
            case AuthenticationOutcome.ServerUnavailable:
                MailServerUnavailable(attempt.Logger, attempt.Address, result.Diagnostic);
                attempt.Refuse(UnavailableLocation, "unavailable", reason: null);
                return false;
            default:
                return true;
        }
    }

    /// <summary>The mailbox is tied to the person at the first sign-in; later the same person (issuer and sub) must come (VIN-308).</summary>
    private static async Task<bool> BoundToPersonAsync(Attempt attempt, string issuer, DateTimeOffset now)
    {
        var http = attempt.Http;

        // VIN-313: a binding that was lost would be made anew for whoever signs in now. Looked at before (nothing is bound while the state is reset) and after the read.
        var epoch = http.RequestServices.GetRequiredService<SharedState.SharedStateEpoch>();
        SubjectCheck check;
        try
        {
            await epoch.EnsureIntactAsync(http.RequestAborted);
            check = await http.RequestServices.GetRequiredService<IOidcSubjectBindings>().CheckOrBindAsync(attempt.Address, issuer, attempt.Subject, now, http.RequestAborted);
            await epoch.EnsureIntactAsync(http.RequestAborted);
        }
        catch (SharedState.SharedStateResetException)
        {
            attempt.Refuse(ResetLocation, "unavailable", "shared_state_reset");
            return false;
        }
        catch (SharedState.SharedStateUnavailableException)
        {
            attempt.Refuse(UnavailableLocation, "unavailable", "shared_state");
            return false;
        }
        catch (OidcBindingUnavailableException exception)
        {
            BindingUnavailable(attempt.Logger, exception.Message);
            attempt.Refuse(UnavailableLocation, "unavailable", "binding_store");
            return false;
        }

        if (check == SubjectCheck.Mismatch)
        {
            SubjectMismatch(attempt.Logger, attempt.Subject);
            attempt.Refuse(SubjectMismatchLocation, "refused", SubjectMismatchReason, withSubject: true);
            return false;
        }

        return true;
    }

    private static async Task StartSessionAsync(Attempt attempt, string userAgent, OAuthGrant grant)
    {
        var http = attempt.Http;
        var services = http.RequestServices;
        var sessions = services.GetRequiredService<SessionService>();
        var previous = SessionCookie.Read(http.Request);
        if (previous is not null)
        {
            await sessions.EndAsync(previous, http.RequestAborted); // a new id on every sign-in: no session fixation
        }

        // The refresh token goes to a chain of its own, and the session refers to it (ADR-0015): the sessions and the scheduled messages of this sign-in share one line of uses.
        var chainId = string.IsNullOrEmpty(grant.Refresh)
            ? null
            : await services.GetRequiredService<IRefreshChains>().CreateAsync(new RefreshGrant(grant.Refresh, grant.RefreshValidUntil), http.RequestAborted);
        var tokens = new OAuthTokens(grant.Access, null, grant.ExpiresAt, chainId is null ? null : grant.RefreshValidUntil, grant.IdToken, chainId);
        var session = await sessions.CreateAsync(attempt.Address, tokens, rememberMe: false, attempt.Ip, http.RequestAborted, SessionDevice.FromUserAgent(userAgent));
        SessionCookie.Write(http.Response, session.Id, rememberMe: false, services.GetRequiredService<IOptions<SessionLifetimeOptions>>().Value, services.GetRequiredService<TimeProvider>());
        _ = await Vinette.Api.Sessions.SessionLimit.EnforceAsync(http, session, http.RequestAborted);
        SignedIn(attempt.Logger, attempt.Address, attempt.Ip);
        attempt.Audit.Record(new Vinette.Api.Audit.AuditEvent("auth.login", "succeeded", attempt.Address, attempt.Ip, new Dictionary<string, string> { ["method"] = "sso", ["subject"] = attempt.Subject }));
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
            parameters.ValidAlgorithms = SignatureAlgorithms;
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
        context.HttpContext.RequestServices.GetRequiredService<Vinette.Api.Audit.IAuditLog>().Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "failed", null, context.HttpContext.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["reason"] = "provider_error" }));
        context.HandleResponse();
        context.Response.Redirect(FailedLocation);
        return Task.CompletedTask;
    }

    /// <summary>The check of <c>email_verified</c> applies when the mailbox comes from the <c>email</c> claim.</summary>
    internal static bool VerifiedEmailRequired(OidcOptions options) =>
        options.RequireVerifiedEmail && string.Equals(options.MailboxClaim, "email", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The <c>acr</c> (one of <c>RequiredAcr</c>) and the <c>amr</c> (at least one of <c>RequiredAmr</c>) of the identity token, as far as the administrator asked for them; nothing asked, nothing checked.
    /// <c>amr</c> is an array: it arrives as one claim per value or as one claim that holds the array.
    /// </summary>
    internal static bool AssuranceMet(IEnumerable<System.Security.Claims.Claim>? claims, OidcOptions options)
    {
        var acr = options.RequiredAcrList();
        if (acr.Length > 0 && !(claims?.Where(c => c.Type == "acr").Any(c => acr.Contains(c.Value, StringComparer.Ordinal)) ?? false))
        {
            return false;
        }

        var amr = options.RequiredAmrList();
        if (amr.Length == 0)
        {
            return true;
        }

        foreach (var claim in claims?.Where(c => c.Type == "amr") ?? [])
        {
            var values = new List<string> { claim.Value };
            if (claim.Value.StartsWith('[') && TryReadArray(claim.Value) is { } array)
            {
                values = array;
            }

            if (values.Any(value => amr.Contains(value, StringComparer.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <c>auth_time</c> (seconds since 1970) of the identity token is no older than <paramref name="maxAge"/>, give or take <see cref="ClockSkew"/>.
    /// A token without it, with another kind of value, or with a time in the future is not fresh.
    /// </summary>
    internal static bool AuthenticationFresh(IEnumerable<System.Security.Claims.Claim>? claims, DateTimeOffset now, TimeSpan maxAge)
    {
        var value = claims?.FirstOrDefault(c => c.Type == "auth_time")?.Value;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age <= maxAge + ClockSkew && age >= -ClockSkew;
    }

    /// <summary>
    /// The identity token as the provider wrote it (its signature was checked in <see cref="RequireSignatureAsync"/>). The handler removes <c>iss</c> and <c>acr</c> from the claims of the principal, so they
    /// are read from the token itself.
    /// </summary>
    internal static Microsoft.IdentityModel.JsonWebTokens.JsonWebToken? ReadIdToken(string? idToken)
    {
        try
        {
            return string.IsNullOrEmpty(idToken) ? null : new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(idToken);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static List<string>? TryReadArray(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>A provider writes the claim as a JSON boolean or as the text "true"; anything else, and no claim, is not verified.</summary>
    internal static bool IsTrue(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The domain after the last @ is among <c>Auth:Oidc:AllowedDomains</c> (any, when none are listed).</summary>
    internal static bool DomainAllowed(string address, OidcOptions options)
    {
        var allowed = options.AllowedDomainList();
        if (allowed.Length == 0)
        {
            return true;
        }

        var at = address.LastIndexOf('@');
        return at >= 0 && allowed.Contains(address[(at + 1)..].ToLowerInvariant(), StringComparer.Ordinal);
    }

    /// <summary>The mailbox address from the identity token: present, one line, a plausible length. Null otherwise.</summary>
    internal static string? MailboxOf(System.Security.Claims.ClaimsPrincipal? principal, string claim)
    {
        var value = principal?.FindFirst(claim)?.Value?.Trim();
        return string.IsNullOrEmpty(value) || value.Length > 254 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ? null : Vinette.Core.Mail.MailboxKey.Of(value);
    }

    // The subject is the provider's own opaque id of the person; the address is what the person may have written themselves, so it is not the evidence.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused: the identity provider does not say the address is verified (email_verified), subject {Subject}")]
    private static partial void EmailNotVerified(ILogger logger, string subject);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused: the domain of the address is not in Auth:Oidc:AllowedDomains, subject {Subject}")]
    private static partial void DomainNotAllowed(ILogger logger, string subject);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused: the mailbox is tied to another person at the identity provider (oidc_subject_mismatch), subject {Subject}")]
    private static partial void SubjectMismatch(ILogger logger, string subject);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused: the identity token does not show the level or method of authentication that Auth:Oidc:RequiredAcr/RequiredAmr ask for (oidc_assurance_insufficient), subject {Subject}")]
    private static partial void AssuranceInsufficient(ILogger logger, string subject);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused: the person signed in at the identity provider longer ago than Hardening:MaxAuthenticationAge allows, or the identity token has no auth_time (oidc_authentication_too_old), subject {Subject}")]
    private static partial void AuthenticationStale(ILogger logger, string subject);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sign-in refused: the identity token has no issuer or no subject")]
    private static partial void NoSubject(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The store of the sign-in bindings is not usable: {Reason}")]
    private static partial void BindingUnavailable(ILogger logger, string reason);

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
