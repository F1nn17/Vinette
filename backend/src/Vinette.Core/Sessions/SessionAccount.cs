namespace Vinette.Core.Sessions;

/// <summary>
/// An extra mailbox a user connected inside a session (VIN-247, ADR-0028). It lives and dies with the session: the password is kept only in this record,
/// encrypted like the password of the main mailbox (<see cref="ICredentialProtector"/>), and goes when the session ends or the account is disconnected.
/// </summary>
/// <param name="Handle">Opaque name of the account inside the session (what the browser sends to say which mailbox a request is for); not a secret.</param>
/// <param name="ServerId">The id of the entry of <c>Accounts:Servers</c> the mailbox is on.</param>
/// <param name="Login">The login (address) of the mailbox on that server.</param>
/// <param name="ProtectedPassword">The encrypted password.</param>
/// <param name="ConnectedAt">When it was connected.</param>
public sealed record SessionAccount(
    string Handle,
    string ServerId,
    string Login,
    ReadOnlyMemory<byte> ProtectedPassword,
    DateTimeOffset ConnectedAt)
{
    /// <summary>Redacted: the password blob must not reach logs.</summary>
    public override string ToString() => $"SessionAccount {{ Handle = {Handle}, ServerId = {ServerId}, Login = {Login}, ProtectedPassword = *** }}";
}

/// <summary>What happened to an attempt to add an account to a session.</summary>
public enum AddAccountResult
{
    Added,
    TooMany,
    NoSession,
}
