namespace Vinette.Core.Sessions;

/// <summary>What a session keeps, encrypted, to open the mailbox with (<c>Auth:Mode</c>).</summary>
public enum SessionSecretKind
{
    /// <summary>The mailbox password.</summary>
    Password,

    /// <summary>The tokens of the organization's identity provider (<see cref="OAuthTokens"/>): the mail server takes the access token (OAUTHBEARER, XOAUTH2).</summary>
    OAuth,
}
