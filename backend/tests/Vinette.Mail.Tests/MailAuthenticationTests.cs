using MailKit.Security;
using Vinette.Mail;

namespace Vinette.Mail.Tests;

/// <summary>How the mail server is shown an access token (VIN-175, ADR-0012): OAUTHBEARER where it is offered, XOAUTH2 otherwise.</summary>
public class MailAuthenticationTests
{
    [Fact]
    public void A_Server_That_Offers_Oauthbearer_Is_Shown_The_Token_That_Way()
    {
        var mechanism = MailAuthentication.OAuthMechanism(["PLAIN", "XOAUTH2", "OAUTHBEARER"], "alice@vinette.test", "token");

        Assert.IsType<SaslMechanismOAuthBearer>(mechanism);
        Assert.Equal("OAUTHBEARER", mechanism.MechanismName);
    }

    [Theory]
    [InlineData("oauthbearer")]
    [InlineData("OAuthBearer")]
    public void The_Name_Of_The_Mechanism_Is_Not_Case_Sensitive(string offered)
    {
        Assert.IsType<SaslMechanismOAuthBearer>(MailAuthentication.OAuthMechanism([offered], "alice@vinette.test", "token"));
    }

    [Fact]
    public void A_Server_That_Has_Only_Xoauth2_Is_Shown_The_Token_That_Way()
    {
        var mechanism = MailAuthentication.OAuthMechanism(["PLAIN", "XOAUTH2"], "alice@vinette.test", "token");

        Assert.IsType<SaslMechanismOAuth2>(mechanism);
        Assert.Equal("XOAUTH2", mechanism.MechanismName);
    }

    [Fact]
    public void A_Server_That_Names_Neither_Is_Tried_With_Xoauth2_So_That_It_Can_Say_So()
    {
        Assert.IsType<SaslMechanismOAuth2>(MailAuthentication.OAuthMechanism(["PLAIN", "LOGIN"], "alice@vinette.test", "token"));
    }
}
