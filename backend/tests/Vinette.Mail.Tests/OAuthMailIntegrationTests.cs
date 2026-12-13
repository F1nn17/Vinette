using MailKit.Security;
using Vinette.Core;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>
/// Sign-in with an access token (SSO, ADR-0012) against a real Dovecot with the <c>oauth2</c> passdb (dovecot-oauth2.cf): what the token-side tests with a
/// fake identity provider could not show, that the mail server itself takes the token over IMAP and submission, and refuses one that is not the mailbox's.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class OAuthMailIntegrationTests(DovecotFixture dovecot)
{
    private static readonly ClientInfo Client = new("203.0.113.7", "Vinette tests");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ImapAuthenticator Authenticator() =>
        new(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(60))); // Dovecot slows down refused logins (up to ~15 s each), more on a busy CI machine

    private static LoginRequest Bearer(string address, string token) => new(address, token, MailAuthKind.OAuth);

    [Fact]
    public async Task The_Token_Of_The_Mailbox_Opens_It()
    {
        var result = await Authenticator().AuthenticateAsync(Bearer(DovecotFixture.Alice.Address, DovecotFixture.AccessTokenFor(DovecotFixture.Alice)), Client, Token);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task The_Token_Of_Another_Mailbox_Is_Refused()
    {
        var result = await Authenticator().AuthenticateAsync(Bearer(DovecotFixture.Bob.Address, DovecotFixture.AccessTokenFor(DovecotFixture.Alice)), Client, Token);

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, result.Outcome);
    }

    [Fact]
    public async Task An_Expired_Or_Forged_Token_Is_Refused()
    {
        var expired = await Authenticator().AuthenticateAsync(Bearer(DovecotFixture.Alice.Address, DovecotFixture.ExpiredAccessTokenFor(DovecotFixture.Alice)), Client, Token);
        var forged = await Authenticator().AuthenticateAsync(Bearer(DovecotFixture.Alice.Address, "not-a-token"), Client, Token);

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, expired.Outcome);
        Assert.Equal(AuthenticationOutcome.InvalidCredentials, forged.Outcome);
    }

    [Fact]
    public async Task A_Token_Is_Not_A_Password_And_A_Password_Is_Not_A_Token()
    {
        var asPassword = await Authenticator().AuthenticateAsync(new LoginRequest(DovecotFixture.Alice.Address, DovecotFixture.AccessTokenFor(DovecotFixture.Alice)), Client, Token);
        var asToken = await Authenticator().AuthenticateAsync(Bearer(DovecotFixture.Alice.Address, DovecotFixture.Alice.Password), Client, Token);

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, asPassword.Outcome);
        Assert.Equal(AuthenticationOutcome.InvalidCredentials, asToken.Outcome);
    }

    [Fact]
    public async Task The_Token_Sends_A_Message_Through_Submission()
    {
        var credentials = new MailCredentials("s", DovecotFixture.Alice.Address, DovecotFixture.AccessTokenFor(DovecotFixture.Alice), Kind: MailAuthKind.OAuth);
        var sender = new SmtpMailSender(new SmtpConnectionSettings(dovecot.Host, dovecot.SubmissionPort, ConnectionSecurity.StartTls, TimeSpan.FromSeconds(30), AllowInvalidCertificate: true));
        var recipient = await dovecot.CreateAccountAsync("oauth-recipient", Token); // a mailbox of its own: the INBOX of alice and bob are counted by other tests
        var raw = "From: alice@vinette.test\r\nTo: " + recipient.Address + "\r\nSubject: sent with a token\r\nMessage-ID: <oauth-" + Guid.NewGuid().ToString("N") + "@vinette.test>\r\nDate: Sat, 12 Dec 2026 10:00:00 +0000\r\n\r\nHello\r\n";

        await sender.SendAsync(credentials, new OutgoingEnvelope(DovecotFixture.Alice.Address, [recipient.Address]), System.Text.Encoding.ASCII.GetBytes(raw), Token);
    }

    [Fact]
    public async Task Submission_Refuses_The_Token_Of_Another_Mailbox()
    {
        var credentials = new MailCredentials("s", DovecotFixture.Bob.Address, DovecotFixture.AccessTokenFor(DovecotFixture.Alice), Kind: MailAuthKind.OAuth);
        var sender = new SmtpMailSender(new SmtpConnectionSettings(dovecot.Host, dovecot.SubmissionPort, ConnectionSecurity.StartTls, TimeSpan.FromSeconds(30), AllowInvalidCertificate: true));
        var raw = "From: bob@vinette.test\r\nTo: alice@vinette.test\r\nSubject: should not go\r\nMessage-ID: <oauth-" + Guid.NewGuid().ToString("N") + "@vinette.test>\r\nDate: Sat, 12 Dec 2026 10:00:00 +0000\r\n\r\nNo\r\n";

        _ = await Assert.ThrowsAsync<MailAccessRevokedException>(() => sender.SendAsync(credentials, new OutgoingEnvelope(DovecotFixture.Bob.Address, [DovecotFixture.Alice.Address]), System.Text.Encoding.ASCII.GetBytes(raw), Token));
    }
}
