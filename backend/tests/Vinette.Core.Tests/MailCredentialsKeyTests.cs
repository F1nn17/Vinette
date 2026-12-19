using Vinette.Core;
using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

/// <summary>The key of what is kept for a mailbox (VIN-247, ADR-0028): an extra account never shares it with the main mailbox or another account.</summary>
public sealed class MailCredentialsKeyTests
{
    private static MailRoute Route(string id) => new(id, "imap.example.org", 993, ConnectionSecurity.Tls, "smtp.example.org", 587, ConnectionSecurity.StartTls);

    private static MailCredentials Primary(string login) => new("s", login, "pw");

    private static MailCredentials Extra(string login, string server) => new("s#a1", login, "pw", Route: Route(server));

    [Fact]
    public void The_Main_Mailbox_Is_Kept_Under_Its_Login_As_Before()
    {
        Assert.Equal("alice@vinette.test", Primary("Alice@Vinette.test").Key);
        Assert.Equal(MailboxKey.Of("Alice@vinette.test"), Primary("Alice@vinette.test").Key);
    }

    [Fact]
    public void The_Same_Login_On_Two_Servers_Or_On_Main_Is_Three_Keys()
    {
        var keys = new[] { Primary("a@x.org").Key, Extra("a@x.org", "work").Key, Extra("a@x.org", "home").Key };

        Assert.Equal(3, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void A_Main_Login_That_Looks_Like_An_Account_Key_Is_Not_One()
    {
        // The id of the server is joined by a control character that a mail server does not take in a login, so a plain "login@id" cannot collide.
        Assert.NotEqual(Primary("a@work").Key, Extra("a", "work").Key);
        Assert.NotEqual(Primary("a@x.org@work").Key, Extra("a@x.org", "work").Key);
    }

    [Fact]
    public void The_Login_Is_Taken_Back_Out_Of_A_Key()
    {
        Assert.Equal("a@x.org", MailCredentials.LoginOf(Extra("a@x.org", "work").Key));
        Assert.Equal("a@x.org", MailCredentials.LoginOf(Primary("a@x.org").Key));
    }

    [Fact]
    public void The_Text_Of_Credentials_Hides_The_Password()
    {
        Assert.DoesNotContain("topsecret", (Extra("a@x.org", "work") with { Password = "topsecret" }).ToString(), StringComparison.Ordinal);
    }
}
