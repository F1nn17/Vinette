using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>
/// Whether the installation requires a second step of signing in (<c>Hardening:Enabled</c>, VIN-305, ADR-0035) and whether a mailbox still has to set one up. It is a question for
/// password sign-in only: where people sign in through the organization the identity provider asks for it.
/// </summary>
public sealed class SecondFactorPolicy(IOptions<HardeningOptions> hardening, IOptions<AuthOptions> auth, TwoFactorService twoFactor, IMemoryCache cache)
{
    /// <summary>How long "this mailbox has a second step" is remembered, so that most requests do not read the document. A step cannot be taken away while the profile is on.</summary>
    private static readonly TimeSpan KnownFor = TimeSpan.FromMinutes(5);

    /// <summary>The profile is on and applies to this sign-in mode.</summary>
    public bool Enforced => hardening.Value.Enabled && auth.Value.Mode == AuthMode.Password && twoFactor.Enabled;

    /// <summary>True while the mailbox has no second step and so may do nothing but set one up. <see cref="TwoFactorUnavailableException"/> when the document cannot be read.</summary>
    public async Task<bool> MustSetUpAsync(string mailbox, CancellationToken cancellationToken)
    {
        if (!Enforced)
        {
            return false;
        }

        var key = "second-factor:" + mailbox;
        if (cache.TryGetValue(key, out _))
        {
            return false;
        }

        if ((await twoFactor.GetAsync(mailbox, cancellationToken).ConfigureAwait(false)).HasSecondFactor)
        {
            _ = cache.Set(key, true, KnownFor);
            return false;
        }

        return true;
    }

    /// <summary>Whether the mailbox would still have a second step after the authenticator app is removed.</summary>
    public static bool KeepsAStepWithoutAuthenticator(TwoFactorRecord record) => record.Passkeys.Count > 0;

    /// <summary>Whether the mailbox would still have a second step after one passkey is removed.</summary>
    public static bool KeepsAStepWithoutPasskey(TwoFactorRecord record) => record.ProtectedTotpSecret is not null || record.Passkeys.Count > 1;
}

/// <summary>
/// After authentication: with the profile on, a signed-in mailbox that has no second step is let through only to what it needs to set one up (the sign-in and second-step endpoints,
/// the current user, the token for changes) and to sign out. Everything else answers 403 <c>second_factor_setup_required</c>. Requests made with a token for scripts are not touched:
/// a token is made from a signed-in browser and has its own limits (ADR-0030, ADR-0035).
/// </summary>
public sealed class SecondFactorSetupMiddleware(RequestDelegate next)
{
    private static readonly string[] AllowedPrefixes = ["/api/v1/auth/", "/api/v1/me", "/api/v1/csrf", "/api/v1/health"];

    public async Task InvokeAsync(HttpContext context, SecondFactorPolicy policy, IProblemDetailsService problems)
    {
        if (!policy.Enforced
            || Vinette.Api.Tokens.AppTokenAuth.Of(context) is not null
            || Vinette.Api.Auth.SessionAuth.GetSession(context) is not { } session
            || Allowed(context.Request.Path))
        {
            await next(context);
            return;
        }

        bool mustSetUp;
        try
        {
            mustSetUp = await policy.MustSetUpAsync(session.Address, context.RequestAborted);
        }
        catch (TwoFactorUnavailableException)
        {
            // Not "has one": a document that cannot be read must not open the mailbox without its second step.
            await RejectAsync(context, problems, StatusCodes.Status503ServiceUnavailable, "The sign-in cannot be completed now.", ErrorCodes.TwoFactorUnavailable);
            return;
        }

        if (mustSetUp)
        {
            await RejectAsync(context, problems, StatusCodes.Status403Forbidden, "Set up the second step of signing in first.", ErrorCodes.SecondFactorSetupRequired);
            return;
        }

        await next(context);
    }

    internal static bool Allowed(PathString path) => AllowedPrefixes.Any(prefix => path.StartsWithSegments(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    private static async Task RejectAsync(HttpContext context, IProblemDetailsService problems, int status, string title, string code)
    {
        context.Response.StatusCode = status;
        _ = await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = { Status = status, Title = title, Extensions = { ["code"] = code } },
        });
    }
}
