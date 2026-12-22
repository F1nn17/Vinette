using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Oidc;

/// <summary>A hint at start (VIN-178): the check of <c>email_verified</c> applies only to the <c>email</c> claim, so for another claim the admin must vouch for it.</summary>
internal sealed partial class OidcStartupNotes(IOptions<AuthOptions> options, ILogger<OidcStartupNotes> logger, IOptions<HardeningOptions>? hardening = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var oidc = options.Value.Oidc;
        if (options.Value.Mode == AuthMode.Oidc && oidc.RequireVerifiedEmail && !string.Equals(oidc.MailboxClaim, "email", StringComparison.OrdinalIgnoreCase))
        {
            OtherClaim(logger, oidc.MailboxClaim);
        }

        // The worst combination: the mailbox comes from the claim the person may be able to edit, and the check that protects it is off (VNT-14).
        if (options.Value.Mode == AuthMode.Oidc && !oidc.RequireVerifiedEmail && string.Equals(oidc.MailboxClaim, "email", StringComparison.OrdinalIgnoreCase))
        {
            VerificationOff(logger);
        }

        // The hardened profile asks for a strong sign-in; only the provider knows how the person proved who they are (VIN-308, ADR-0036).
        if (options.Value.Mode == AuthMode.Oidc && hardening?.Value.Enabled == true && oidc.RequiredAcrList().Length == 0 && oidc.RequiredAmrList().Length == 0)
        {
            NoAssuranceRequired(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth:Oidc:RequireVerifiedEmail is off while the mailbox comes from the email claim: anyone who can put another person's address in their own profile at the identity provider opens that person's mailbox. Use a claim the user cannot change (Auth:Oidc:MailboxClaim, for example preferred_username or upn), or limit the domains (Auth:Oidc:AllowedDomains), or turn the check back on (docs/admin-guide.md)")]
    private static partial void VerificationOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hardening:Enabled is on with the sign-in through an identity provider, but neither Auth:Oidc:RequiredAcr nor Auth:Oidc:RequiredAmr is set: Vinette does not ask how the person proved who they are (for example with a second step at the provider). Set one of them (docs/admin-guide.md)")]
    private static partial void NoAssuranceRequired(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth:Oidc:MailboxClaim is {Claim}, not email: Auth:Oidc:RequireVerifiedEmail does not apply to it. Make sure the identity provider fills this claim itself and the user cannot change it (docs/admin-guide.md)")]
    private static partial void OtherClaim(ILogger logger, string claim);
}
