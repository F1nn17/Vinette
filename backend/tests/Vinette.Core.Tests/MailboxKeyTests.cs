using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

/// <summary>The one key of a mailbox (HAI-1154 S4): only A-Z are folded, nothing else makes two logins one.</summary>
public sealed class MailboxKeyTests
{
    [Theory]
    [InlineData("alice@vinette.test", "alice@vinette.test")]
    [InlineData("  Alice@Vinette.TEST ", "alice@vinette.test")]
    [InlineData("ALICE", "alice")]
    public void Letters_A_To_Z_Are_Made_Lower_Case_And_The_Ends_Are_Trimmed(string login, string key) => Assert.Equal(key, MailboxKey.Of(login, caseSensitive: false));

    [Fact]
    public void A_Login_With_A_Dotless_I_Is_Not_The_Login_With_An_I()
    {
        // ToUpperInvariant("ı") is "I": a store that folds that way would give "alıce" the files of "alice".
        Assert.NotEqual(MailboxKey.Of("alice@vinette.test", false), MailboxKey.Of("alıce@vinette.test", false));
        Assert.NotEqual(MailboxKey.Of("kate@vinette.test", false), MailboxKey.Of("Kate@vinette.test", false)); // the Kelvin sign
        Assert.NotEqual(MailboxKey.Of("ivan@vinette.test", false), MailboxKey.Of("İvan@vinette.test", false)); // dotted capital I
    }

    [Fact]
    public void Cyrillic_Is_Left_As_It_Is()
    {
        Assert.Equal("Анна@vinette.test", MailboxKey.Of("Анна@Vinette.test", false));
        Assert.NotEqual(MailboxKey.Of("анна@vinette.test", false), MailboxKey.Of("Анна@vinette.test", false));
    }

    [Fact]
    public void The_Key_Of_A_Key_Is_Itself()
    {
        var key = MailboxKey.Of("Bob@Vinette.test", false);

        Assert.Equal(key, MailboxKey.Of(key, false));
    }

    [Fact]
    public void A_Server_That_Tells_Case_Apart_Has_Two_Mailboxes()
    {
        Assert.NotEqual(MailboxKey.Of("Bob@vinette.test", caseSensitive: true), MailboxKey.Of("bob@vinette.test", caseSensitive: true));
        Assert.Equal("Bob@vinette.test", MailboxKey.Of(" Bob@vinette.test ", caseSensitive: true));
    }

    [Fact]
    public void Same_Compares_Keys()
    {
        Assert.True(MailboxKey.Same("Alice@x.test", "alice@x.test"));
        Assert.False(MailboxKey.Same("alice@x.test", "alıce@x.test"));
        Assert.False(MailboxKey.Same(null, "alice@x.test"));
    }
}
