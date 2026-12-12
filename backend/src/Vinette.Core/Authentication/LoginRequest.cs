namespace Vinette.Core.Authentication;

/// <summary>
/// Credentials entered on the login screen. The password lives in memory only for the duration of the request;
/// it is never logged (see <see cref="ToString"/>) and is stored only in protected form (<see cref="Sessions.Session"/>).
/// In the SSO mode <see cref="Password"/> is the access token and <see cref="Kind"/> says so: the mail server is asked once whether it takes it.
/// </summary>
public sealed record LoginRequest(string Address, string Password, Mail.MailAuthKind Kind = Mail.MailAuthKind.Password)
{
    /// <summary>Redacted: the generated ToString of a record would print the password.</summary>
    public override string ToString() => $"LoginRequest {{ Address = {Address}, Password = *** }}";
}
