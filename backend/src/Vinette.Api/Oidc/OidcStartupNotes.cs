using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Oidc;

/// <summary>A hint at start (VIN-178): the check of <c>email_verified</c> applies only to the <c>email</c> claim, so for another claim the admin must vouch for it.</summary>
internal sealed partial class OidcStartupNotes(IOptions<AuthOptions> options, ILogger<OidcStartupNotes> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var oidc = options.Value.Oidc;
        if (options.Value.Mode == AuthMode.Oidc && oidc.RequireVerifiedEmail && !string.Equals(oidc.MailboxClaim, "email", StringComparison.OrdinalIgnoreCase))
        {
            OtherClaim(logger, oidc.MailboxClaim);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth:Oidc:MailboxClaim is {Claim}, not email: Auth:Oidc:RequireVerifiedEmail does not apply to it. Make sure the identity provider fills this claim itself and the user cannot change it (docs/admin-guide.md)")]
    private static partial void OtherClaim(ILogger logger, string claim);
}
