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

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1502", Justification = "Complexity 36 when the limit of 25 was introduced (VIN-316).")]
    internal static async Task CompleteAsync(TicketReceivedContext context)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Vinette.Api.Auth.Oidc");
        var options = services.GetRequiredService<IOptions<AuthOptions>>().Value.Oidc;
        var time = services.GetRequiredService<TimeProvider>();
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

        // The address names the mailbox, and the mail server trusts the same claim: it must be one the person cannot have written themselves (VIN-178).
        var subject = context.Principal?.FindFirst("sub")?.Value ?? "unknown";
        if (VerifiedEmailRequired(options) && !IsTrue(context.Principal?.FindFirst("email_verified")?.Value))
        {
            EmailNotVerified(logger, subject);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "refused", address, ip, new Dictionary<string, string> { ["reason"] = "email_not_verified", ["subject"] = subject }));
            http.Response.Redirect(UnverifiedLocation);
            return;
        }

        if (!DomainAllowed(address, options))
        {
            DomainNotAllowed(logger, subject);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "refused", address, ip, new Dictionary<string, string> { ["reason"] = "domain_not_allowed", ["subject"] = subject }));
            http.Response.Redirect(DeniedLocation);
            return;
        }

        // How the person proved who they are (VIN-308): when the administrator names the levels or methods that count, a token without one of them does not sign in.
        var idToken = ReadIdToken(properties.GetTokenValue("id_token"));
        if (!AssuranceMet(idToken?.Claims, options))
        {
            AssuranceInsufficient(logger, subject);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "refused", address, ip, new Dictionary<string, string> { ["reason"] = AssuranceReason, ["subject"] = subject }));
            http.Response.Redirect(AssuranceLocation);
            return;
        }

        // How long ago the person proved who they are (VIN-318): with the hardened profile it must be recent; max_age asked the provider for that, and this checks it did.
        var hardening = services.GetRequiredService<IOptions<HardeningOptions>>().Value;
        if (hardening.Enabled && !AuthenticationFresh(idToken?.Claims, time.GetUtcNow(), hardening.MaxAuthenticationAge))
        {
            AuthenticationStale(logger, subject);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "refused", address, ip, new Dictionary<string, string> { ["reason"] = StaleReason, ["subject"] = subject }));
            http.Response.Redirect(StaleLocation);
            return;
        }

        var issuer = idToken?.Issuer;
        if (string.IsNullOrEmpty(issuer) || subject == "unknown" || issuer.Length > 512 || subject.Length > 512)
        {
            NoSubject(logger);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "failed", address, ip, new Dictionary<string, string> { ["reason"] = "no_subject" }));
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
        var validUntil = now + refreshLifetime;

        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        var client = new ClientInfo(clientIp, userAgent.Length > 256 ? userAgent[..256] : userAgent);
        var result = await services.GetRequiredService<IAuthenticator>()
            .AuthenticateAsync(new LoginRequest(address, access, MailAuthKind.OAuth), client, http.RequestAborted);
        switch (result.Outcome)
        {
            case AuthenticationOutcome.InvalidCredentials:
                MailServerRefused(logger, address, clientIp);
                audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "refused", address, clientIp, new Dictionary<string, string> { ["reason"] = "mail_server_refused", ["subject"] = subject }));
                http.Response.Redirect(DeniedLocation);
                return;
            case AuthenticationOutcome.ServerUnavailable:
                MailServerUnavailable(logger, address, result.Diagnostic);
                audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "unavailable", address, clientIp));
                http.Response.Redirect(UnavailableLocation);
                return;
        }

        // The mailbox is tied to the person at the first sign-in; later the same person (issuer and sub) must come (VIN-308). After the mail server has taken the token, so that a person it refuses ties nothing.
        // VIN-313: a binding that was lost would be made anew for whoever signs in now. Looked at before (nothing is bound while the state is reset) and after the read.
        var epoch = services.GetRequiredService<SharedState.SharedStateEpoch>();
        SubjectCheck check;
        try
        {
            await epoch.EnsureIntactAsync(http.RequestAborted);
            check = await services.GetRequiredService<IOidcSubjectBindings>().CheckOrBindAsync(address, issuer, subject, now, http.RequestAborted);
            await epoch.EnsureIntactAsync(http.RequestAborted);
        }
        catch (SharedState.SharedStateResetException)
        {
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "unavailable", address, clientIp, new Dictionary<string, string> { ["reason"] = "shared_state_reset" }));
            http.Response.Redirect(ResetLocation);
            return;
        }
        catch (SharedState.SharedStateUnavailableException)
        {
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "unavailable", address, clientIp, new Dictionary<string, string> { ["reason"] = "shared_state" }));
            http.Response.Redirect(UnavailableLocation);
            return;
        }
        catch (OidcBindingUnavailableException exception)
        {
            BindingUnavailable(logger, exception.Message);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "unavailable", address, clientIp, new Dictionary<string, string> { ["reason"] = "binding_store" }));
            http.Response.Redirect(UnavailableLocation);
            return;
        }

        if (check == SubjectCheck.Mismatch)
        {
            SubjectMismatch(logger, subject);
            audit.Record(new Vinette.Api.Audit.AuditEvent("auth.sso", "refused", address, clientIp, new Dictionary<string, string> { ["reason"] = SubjectMismatchReason, ["subject"] = subject }));
            http.Response.Redirect(SubjectMismatchLocation);
            return;
        }

        var sessions = services.GetRequiredService<SessionService>();
        var previous = SessionCookie.Read(http.Request);
        if (previous is not null)
        {
            await sessions.EndAsync(previous, http.RequestAborted); // a new id on every sign-in: no session fixation
        }

        // The refresh token goes to a chain of its own, and the session refers to it (ADR-0015): the sessions and the scheduled messages of this sign-in share one line of uses.
        var chainId = string.IsNullOrEmpty(refresh) ? null : await services.GetRequiredService<IRefreshChains>().CreateAsync(new RefreshGrant(refresh, validUntil), http.RequestAborted);
        var tokens = new OAuthTokens(access, null, expiresAt, chainId is null ? null : validUntil, properties.GetTokenValue("id_token"), chainId);
        var session = await sessions.CreateAsync(address, tokens, rememberMe: false, clientIp, http.RequestAborted, SessionDevice.FromUserAgent(userAgent));
        SessionCookie.Write(http.Response, session.Id, rememberMe: false, services.GetRequiredService<IOptions<SessionLifetimeOptions>>().Value, time);
        _ = await Vinette.Api.Sessions.SessionLimit.EnforceAsync(http, session, http.RequestAborted);
        SignedIn(logger, address, clientIp);
        audit.Record(new Vinette.Api.Audit.AuditEvent("auth.login", "succeeded", address, clientIp, new Dictionary<string, string> { ["method"] = "sso", ["subject"] = subject }));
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
