using MailKit;
using MailKit.Security;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Shows the mail server who the user is: the password, or (SSO mode) the access token of the identity provider.</summary>
internal static class MailAuthentication
{
    /// <summary>
    /// The SASL mechanism for an access token among the ones the server offers: OAUTHBEARER (RFC 7628) when it has it, otherwise XOAUTH2, which
    /// Dovecot also takes. A server that lists neither is tried with XOAUTH2 anyway: it will say so.
    /// </summary>
    internal static SaslMechanism OAuthMechanism(IEnumerable<string> offered, string address, string accessToken)
    {
        ArgumentNullException.ThrowIfNull(offered);
        return offered.Contains("OAUTHBEARER", StringComparer.OrdinalIgnoreCase)
            ? new SaslMechanismOAuthBearer(address, accessToken)
            : new SaslMechanismOAuth2(address, accessToken);
    }

    internal static Task AuthenticateAsync(IMailService client, MailCredentials credentials, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(credentials);
        return credentials.Kind == MailAuthKind.OAuth
            ? client.AuthenticateAsync(OAuthMechanism(client.AuthenticationMechanisms, credentials.Address, credentials.Password), cancellationToken)
            : client.AuthenticateAsync(credentials.Address, credentials.Password, cancellationToken);
    }
}
