using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Vinette.Api.Configuration;

namespace Vinette.Api.Oidc;

/// <summary>Sign-in through the organization's identity provider (OpenID Connect, ADR-0012). Wired only when <c>Auth:Mode</c> is <c>Oidc</c>.</summary>
public static class OidcServices
{
    /// <summary>The name of the OpenID Connect scheme.</summary>
    public const string Scheme = "VinetteOidc";

    /// <summary>Where the identity provider sends the person back to (the redirect address to register with it).</summary>
    public const string CallbackPath = "/api/v1/auth/oidc/callback";

    /// <summary>Whether <c>Auth:Mode</c> is <c>Oidc</c> for this configuration.</summary>
    public static AuthOptions ReadOptions(IConfiguration configuration) =>
        configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();

    public static AuthenticationBuilder AddVinetteOidc(this AuthenticationBuilder builder, AuthOptions auth)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(auth);
        _ = builder.Services.AddSingleton<IOidcTokenClient, OidcTokenClient>();
        builder.Services.TryAddSingleton<SharedState.RedisCasDocuments>();
        _ = builder.Services.AddSingleton<IRefreshChains>(sp => sp.GetRequiredService<IOptions<SchedulingOptions>>().Value.Store == DocumentStoreKind.Redis
            ? ActivatorUtilities.CreateInstance<RedisRefreshChains>(sp)
            : ActivatorUtilities.CreateInstance<FileRefreshChains>(sp));
        _ = builder.Services.AddSingleton<RefreshTurns>();
        _ = builder.Services.AddHostedService<RefreshChainSweeper>();
        _ = builder.Services.AddSingleton<OidcSessionRefresher>();
        _ = builder.Services.AddHostedService<OidcStartupNotes>();
        var oidc = auth.Oidc;
        return builder.AddOpenIdConnect(Scheme, options =>
        {
            options.Authority = oidc.Authority;
            options.ClientId = oidc.ClientId;
            options.ClientSecret = oidc.ClientSecret;
            options.RequireHttpsMetadata = !oidc.AllowInsecureMetadata;
            options.ResponseType = OpenIdConnectResponseType.Code; // authorization code with PKCE: the tokens never pass through the browser
            options.UsePkce = true;
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.SaveTokens = true;
            options.GetClaimsFromUserInfoEndpoint = false;
            options.MapInboundClaims = false; // the claim keeps its name in the token: Auth:Oidc:MailboxClaim says which one
            options.CallbackPath = CallbackPath;
            options.SignedOutCallbackPath = PathString.Empty; // Vinette signs out itself; the provider's own pages are not ours to answer
            options.RemoteSignOutPath = PathString.Empty;
            options.Scope.Clear();
            foreach (var scope in oidc.ScopeList())
            {
                options.Scope.Add(scope);
            }

            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = oidc.MailboxClaim,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                RequireSignedTokens = true, // alg=none is refused
                RequireExpirationTime = true,
            };

            // Only for the time of the sign-in; the correlation and nonce cookies come back on a top-level redirect from the provider.
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
            options.NonceCookie.SameSite = SameSiteMode.Lax;
            options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;

            options.Events = new OpenIdConnectEvents
            {
                OnTokenResponseReceived = context =>
                {
                    if (context.TokenEndpointResponse?.GetParameter("refresh_expires_in") is { Length: > 0 } refreshExpiresIn)
                    {
                        if (context.Properties is { } props) { props.Items[OidcSignIn.RefreshExpiresInKey] = refreshExpiresIn; }
                    }

                    return Task.CompletedTask;
                },
                OnTokenValidated = OidcSignIn.RequireSignatureAsync,
                OnTicketReceived = OidcSignIn.CompleteAsync,
                OnRemoteFailure = OidcSignIn.FailedAsync,
            };
        });
    }
}
