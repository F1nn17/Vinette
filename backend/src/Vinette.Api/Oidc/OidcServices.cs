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

    /// <summary>With the Redis store, moves the binding files into Redis (or, with <c>ExportToFiles</c>, Redis back into files) before anything uses the store.</summary>
    private static async Task MigrateBindingsAsync(IServiceProvider sp, CancellationToken cancellationToken)
    {
        var options = sp.GetRequiredService<IOptions<AuthOptions>>().Value.Oidc;
        if (options.Store != DocumentStoreKind.Redis)
        {
            return;
        }

        var directory = Path.Combine(Settings.FileUserSettingsStore.ResolveDirectory(sp.GetRequiredService<IOptions<SettingsOptions>>().Value.Path), OidcSubjectDocument.Kind);
        var migration = new SharedState.RedisDocumentMigration(OidcSubjectDocument.Kind, directory, OidcSubjectDocument.IsDocument, 64, sp.GetRequiredService<SharedState.RedisCasDocuments>(), sp.GetRequiredService<ILogger<SharedState.RedisDocumentMigration>>());
        _ = options.ExportToFiles
            ? await migration.ExportAsync(cancellationToken).ConfigureAwait(false)
            : options.ImportFromFiles ? await migration.ImportAsync(cancellationToken).ConfigureAwait(false) : 0;
    }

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
        builder.Services.AddSingleton<IValidateOptions<AuthOptions>, OidcStoreValidator>();
        _ = builder.Services.AddSingleton<IOidcSubjectBindings>(sp => sp.GetRequiredService<IOptions<AuthOptions>>().Value.Oidc.Store == DocumentStoreKind.Redis
            ? ActivatorUtilities.CreateInstance<RedisOidcSubjectBindings>(sp)
            : ActivatorUtilities.CreateInstance<FileOidcSubjectBindings>(sp));
        _ = SharedState.DocumentMigrationRegistrations.AddDocumentMigration(builder.Services, OidcSubjectDocument.Kind, MigrateBindingsAsync);
        _ = builder.Services.AddHostedService<RefreshChainSweeper>();
        _ = builder.Services.AddSingleton<OidcSessionRefresher>();
        _ = builder.Services.AddHostedService<OidcStartupNotes>();
        // The hardened profile asks for a recent sign-in at the provider (max_age); the token's auth_time is checked in OidcSignIn (VIN-318).
        _ = builder.Services.AddOptions<OpenIdConnectOptions>(Scheme).Configure<IOptions<HardeningOptions>>((options, hardening) =>
        {
            if (hardening.Value.Enabled)
            {
                options.MaxAge = hardening.Value.MaxAuthenticationAge;
            }
        });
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
