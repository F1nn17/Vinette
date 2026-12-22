using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

/// <summary>What a message's List-Unsubscribe header may offer: only what is safe to act on is taken.</summary>
public sealed class UnsubscribeHeadersTests
{
    [Fact]
    public void An_Https_Address_And_A_Mail_Address_Are_Both_Taken()
    {
        var info = UnsubscribeHeaders.Parse("<mailto:leave@lists.example.org?subject=bye%20now&body=Please%0Aremove>, <https://lists.example.org/u/1>", null);

        Assert.NotNull(info);
        Assert.Equal("https://lists.example.org/u/1", info.Links.Single().AbsoluteUri);
        Assert.Equal(new UnsubscribeMail("leave@lists.example.org", "bye now", "Please\nremove"), info.Mail);
        Assert.False(info.OneClick);
    }

    [Fact]
    public void One_Click_Needs_The_Post_Header_And_An_Https_Address()
    {
        Assert.True(UnsubscribeHeaders.Parse("<https://a.example/u>", "List-Unsubscribe=One-Click")!.OneClick);
        Assert.True(UnsubscribeHeaders.Parse("<https://a.example/u>", " list-unsubscribe=one-click ")!.OneClick);
        Assert.False(UnsubscribeHeaders.Parse("<https://a.example/u>", null)!.OneClick);
        Assert.False(UnsubscribeHeaders.Parse("<https://a.example/u>", "something else")!.OneClick);
        Assert.False(UnsubscribeHeaders.Parse("<mailto:a@b.example>", "List-Unsubscribe=One-Click")!.OneClick);
    }

    [Theory]
    [InlineData("<http://a.example/u>")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("<ftp://a.example/u>")]
    [InlineData("<https://user:pw@a.example/u>")]
    [InlineData("<https://>")]
    [InlineData("<not an address>")]
    [InlineData("https://a.example/u")]
    [InlineData("")]
    [InlineData("   ")]
    public void Anything_Else_Gives_Nothing(string value)
    {
        Assert.Null(UnsubscribeHeaders.Parse(value, "List-Unsubscribe=One-Click"));
    }

    [Theory]
    [InlineData("<mailto:a@b.example,c@d.example>")]
    [InlineData("<mailto:a@@b.example>")]
    [InlineData("<mailto:@b.example>")]
    [InlineData("<mailto:a%0D%0ABcc:x@y.example@b.example>")]
    [InlineData("<mailto:a b@c.example>")]
    [InlineData("<mailto:>")]
    public void A_Mail_Address_That_Is_Not_One_Address_Is_Refused(string value)
    {
        Assert.Null(UnsubscribeHeaders.Parse(value, null));
    }

    [Fact]
    public void A_Subject_With_A_Line_Break_Is_Left_Out_And_The_Rest_Is_Kept()
    {
        var info = UnsubscribeHeaders.Parse("<mailto:a@b.example?subject=x%0D%0ABcc:y@z.example&body=ok>", null);

        Assert.NotNull(info?.Mail);
        Assert.Null(info.Mail.Subject);
        Assert.Equal("ok", info.Mail.Body);
    }

    [Fact]
    public void Too_Long_Addresses_Are_Left_Out()
    {
        Assert.Null(UnsubscribeHeaders.Parse("<https://a.example/" + new string('x', UnsubscribeHeaders.MaxLinkLength) + ">", null));
    }

    [Fact]
    public void Only_The_First_Mail_Address_Counts()
    {
        var info = UnsubscribeHeaders.Parse("<mailto:one@b.example>, <mailto:two@b.example>", null);

        Assert.Equal("one@b.example", info?.Mail?.Address);
    }

    [Fact]
    public void The_Header_And_The_Parts_Of_A_Mail_Are_Taken_Up_To_Their_Limits()
    {
        var link = "<https://a.example/" + new string('x', UnsubscribeHeaders.MaxLinkLength - "https://a.example/".Length) + ">";
        var header = "<https://a.example/u>" + new string(' ', 8000 - "<https://a.example/u>".Length);
        var address = new string('a', 254 - "@b.example".Length) + "@b.example";
        var mail = UnsubscribeHeaders.Parse($"<mailto:{address}?subject={new string('s', 200)}&body={new string('b', 1000)}>", null)!.Mail!;

        Assert.NotNull(UnsubscribeHeaders.Parse(link, null));
        Assert.NotNull(UnsubscribeHeaders.Parse(header, null));
        Assert.Null(UnsubscribeHeaders.Parse(header + " ", null));
        Assert.Equal((address, 200, 1000), (mail.Address, mail.Subject!.Length, mail.Body!.Length));
        Assert.Null(UnsubscribeHeaders.Parse("<mailto:a" + address + ">", null));
        var longer = UnsubscribeHeaders.Parse($"<mailto:a@b.example?subject={new string('s', 201)}&body={new string('b', 1001)}>", null)!.Mail!;
        Assert.Equal(new UnsubscribeMail("a@b.example", null, null), longer);
    }

    [Theory]
    [InlineData("<mailto:a;b@c.example>")]
    [InlineData("<mailto:a%3Cb@c.example>")]
    [InlineData("<mailto:a%3E@c.example>")]
    [InlineData("<mailto:a%22@c.example>")]
    [InlineData("<mailto:a@>")]
    [InlineData("<mailto:?subject=x>")]
    public void An_Address_With_A_Separator_Or_Without_A_Side_Is_Refused(string value) => Assert.Null(UnsubscribeHeaders.Parse(value, null));

    [Fact]
    public void Odd_Parameters_Are_Passed_Over()
    {
        var mail = UnsubscribeHeaders.Parse("<mailto:a@b.example?=x&subject&&other=1&Subject=yes&Body=a%09b%01c>", null)!.Mail!;

        Assert.Equal(new UnsubscribeMail("a@b.example", "yes", "a\tbc"), mail);
    }

    [Fact]
    public void A_Link_With_A_Control_Character_Is_Left_Out() => Assert.Null(UnsubscribeHeaders.Parse("<https://a.example/u\u0001v>", null));
}
