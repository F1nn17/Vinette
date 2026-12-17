namespace Vinette.Core.Sessions;

/// <summary>What a session keeps, encrypted, to open the mailbox with (<c>Auth:Mode</c>).</summary>
public enum SessionSecretKind
{
    /// <summary>The mailbox password.</summary>
    Password,

    /// <summary>The tokens of the organization's identity provider (<see cref="OAuthTokens"/>): the mail server takes the access token (OAUTHBEARER, XOAUTH2).</summary>
    OAuth,

    /// <summary>
    /// A sign-in that has passed the password and waits for the second factor (VIN-213): it holds the encrypted password like a password session, but opens nothing,
    /// is not counted among the user's sessions, and runs out after a few minutes. The second factor turns it into a session of kind <see cref="Password"/>.
    /// </summary>
    PasswordAwaitingSecondFactor,
}
