namespace Vinette.Core.Sessions;

/// <summary>
/// A signed-in user. The browser only ever sees <see cref="Id"/> (httpOnly cookie); the password is kept on the
/// server and only in protected form (<see cref="ICredentialProtector"/>).
/// </summary>
/// <param name="Id">Opaque identifier, see <see cref="SessionId"/>.</param>
/// <param name="Address">The mailbox address the user logged in with.</param>
/// <param name="ProtectedPassword">Encrypted password; decrypted only to open a mail server connection.</param>
/// <param name="CreatedAt">Absolute lifetime (Session:MaxLifetime) is counted from here.</param>
/// <param name="LastSeenAt">Idle timeout (Session:IdleTimeout) is counted from here.</param>
/// <param name="RememberMe">The user chose to stay signed in.</param>
/// <param name="ClientIp">Client address at login, for audit.</param>
/// <param name="Accounts">The extra mailboxes connected in this session (VIN-247); null or empty when there are none.</param>
/// <param name="Device">What the session was opened from, as far as it was recognised (VIN-331); null in a session made before it was kept.</param>
/// <param name="Kind">What <paramref name="ProtectedPassword"/> holds: the password, or the serialized <see cref="OAuthTokens"/> of the SSO mode.</param>
public sealed record Session(
    string Id,
    string Address,
    ReadOnlyMemory<byte> ProtectedPassword,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    bool RememberMe,
    string? ClientIp,
    SessionSecretKind Kind = SessionSecretKind.Password,
    IReadOnlyList<SessionAccount>? Accounts = null,
    SessionDevice? Device = null)
{
    /// <summary>Redacted: the session id is a bearer secret and the password blob must not reach logs.</summary>
    public override string ToString() =>
        $"Session {{ Address = {Address}, CreatedAt = {CreatedAt:O}, Id = ***, ProtectedPassword = *** }}";
}
