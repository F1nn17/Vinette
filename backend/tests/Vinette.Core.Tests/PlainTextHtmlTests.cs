using System.Diagnostics;
using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

public class PlainTextHtmlTests
{
    private static string Html(string text) => PlainTextHtml.ToHtml(text, out _);

    [Fact]
    public void Nothing_Gives_Nothing()
    {
        Assert.Equal(string.Empty, Html(string.Empty));
        Assert.Equal(string.Empty, PlainTextHtml.ToHtml(null, out var truncated));
        Assert.False(truncated);
    }

    [Fact]
    public void The_Text_Is_Escaped_So_That_Nothing_In_It_Is_Markup()
    {
        var html = Html("<script>alert(\"x\")</script> & <b>bold</b> 'q'");

        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt; &amp; &lt;b&gt;bold&lt;/b&gt; &#39;q&#39;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Line_Breaks_And_Spaces_Are_Kept()
    {
        var html = Html("one\r\ntwo\rthree\n\n  indented");

        Assert.Contains("one\ntwo\nthree\n\n  indented", html, StringComparison.Ordinal);
        Assert.StartsWith("<div style=\"white-space:pre-wrap", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("see https://example.org/a?b=1&c=2 now", "href=\"https://example.org/a?b=1&amp;c=2\"", ">https://example.org/a?b=1&amp;c=2</a>")]
    [InlineData("see http://example.org now", "href=\"http://example.org\"", ">http://example.org</a>")]
    [InlineData("see www.example.org now", "href=\"https://www.example.org\"", ">www.example.org</a>")]
    [InlineData("mail anna@example.org please", "href=\"mailto:anna@example.org\"", ">anna@example.org</a>")]
    [InlineData("mail anna.smirnova+work@mail.example.org.", "href=\"mailto:anna.smirnova+work@mail.example.org\"", ">anna.smirnova+work@mail.example.org</a>")]
    public void Addresses_Become_Links(string text, string href, string label)
    {
        var html = Html(text);

        Assert.Contains(href, html, StringComparison.Ordinal);
        Assert.Contains(label, html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Go to https://example.org/page.", "href=\"https://example.org/page\"")]
    [InlineData("Is it https://example.org/page?", "href=\"https://example.org/page\"")]
    [InlineData("(see https://example.org/page)", "href=\"https://example.org/page\"")]
    [InlineData("<https://example.org/page>", "href=\"https://example.org/page\"")]
    [InlineData("\"https://example.org/page\"", "href=\"https://example.org/page\"")]
    [InlineData("https://en.wikipedia.org/wiki/Mail_(disambiguation)", "href=\"https://en.wikipedia.org/wiki/Mail_(disambiguation)\"")]
    [InlineData("a, https://example.org/page, b", "href=\"https://example.org/page\"")]
    public void The_Punctuation_Around_An_Address_Is_Not_Part_Of_It(string text, string href)
    {
        Assert.Contains(href, Html(text), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("ftp://example.org/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://")]
    [InlineData("http:// not a link")]
    [InlineData("example@")]
    [InlineData("a@b")]
    [InlineData("@handle and user@localhost")]
    public void Anything_That_Is_Not_A_Web_Or_Mail_Address_Stays_Plain_Text(string text)
    {
        Assert.DoesNotContain("<a ", Html(text), StringComparison.Ordinal);
    }

    [Fact]
    public void An_Address_With_Markup_Characters_Cannot_Break_Out_Of_The_Link()
    {
        var html = Html("https://example.org/\"onmouseover=\"alert(1) and https://example.org/<img src=x onerror=alert(1)>");

        Assert.DoesNotContain("onmouseover=\"alert", html.Replace("&quot;", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.DoesNotContain("\"onmouseover", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_Addresses_On_One_Line_Are_Two_Links()
    {
        var html = Html("https://a.example/x https://b.example/y anna@example.org");

        Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(html, "<a href="));
    }

    [Fact]
    public void Quoted_Lines_Become_Nested_Quotations_And_The_Marker_Is_Not_Shown()
    {
        var html = Html("Anna wrote:\n> first\n> second\n>> deeper\n> back\nmy reply");

        Assert.Contains("<blockquote>first\nsecond<blockquote>deeper</blockquote>back</blockquote>my reply", html, StringComparison.Ordinal);
        Assert.DoesNotContain("&gt;", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("> one", 1)]
    [InlineData(">> two", 2)]
    [InlineData("> > two", 2)]
    [InlineData(" >  > two with spaces", 2)]
    public void The_Depth_Of_A_Quotation_Is_Counted_Whatever_The_Spacing(string line, int depth)
    {
        Assert.Equal(depth, System.Text.RegularExpressions.Regex.Count(Html(line), "<blockquote>"));
    }

    [Fact]
    public void A_Greater_Than_Sign_In_The_Middle_Of_A_Line_Is_Just_Text()
    {
        var html = Html("1 > 0 and a -> b");

        Assert.DoesNotContain("<blockquote>", html, StringComparison.Ordinal);
        Assert.Contains("1 &gt; 0 and a -&gt; b", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Quotations_Nested_Absurdly_Deep_Are_Limited()
    {
        var html = Html(new string('>', 500) + " text");

        Assert.True(System.Text.RegularExpressions.Regex.Count(html, "<blockquote>") <= 8);
        Assert.Contains("text", html, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Text_Longer_Than_The_Limit_Is_Cut_And_Says_So()
    {
        var html = PlainTextHtml.ToHtml(new string('a', PlainTextHtml.MaxLength + 10), out var truncated);

        Assert.True(truncated);
        Assert.True(html.Length < PlainTextHtml.MaxLength + 200);
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(5_000, false)]
    public void The_Length_Asked_For_Is_The_Length_Converted(int limit, bool cut)
    {
        var html = PlainTextHtml.ToHtml(new string('a', 1_000) + " " + new string('b', 3_000), out var truncated, limit);

        Assert.Equal(cut, truncated);
        Assert.Equal(cut, html.Length < 1_500);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void A_Silly_Length_Is_Brought_Into_Range(int limit)
    {
        var html = PlainTextHtml.ToHtml(new string('a', PlainTextHtml.MaxLength + 50), out var truncated, limit);

        Assert.True(truncated);
        Assert.True(html.Length < PlainTextHtml.MaxLength + 200);
    }

    [Fact]
    public void Hostile_Input_Is_Handled_In_Linear_Time()
    {
        // Many things that look like the beginning of an address, none of which is one.
        var inputs = new[]
        {
            string.Concat(Enumerable.Repeat("http://", 20_000)),
            string.Concat(Enumerable.Repeat("a@", 50_000)),
            new string('a', 200_000) + "@",
            string.Concat(Enumerable.Repeat("www.", 50_000)),
            string.Concat(Enumerable.Repeat("(", 100_000)) + "https://a.example/",
            "https://a.example/" + string.Concat(Enumerable.Repeat(")", 100_000)),
            string.Join("\n", Enumerable.Repeat("> ", 50_000)),
        };

        var watch = Stopwatch.StartNew();
        foreach (var input in inputs)
        {
            _ = PlainTextHtml.ToHtml(input, out _);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Took {watch.Elapsed}");
    }

    [Fact]
    public void Cyrillic_And_Other_Scripts_Pass_Through()
    {
        Assert.Contains("Привет, мир! 日本語", Html("Привет, мир! 日本語"), StringComparison.Ordinal);
    }

    private const string Open = "<div style=\"white-space:pre-wrap;word-wrap:break-word\">";

    private static string Link(string target, string? label = null) => $"<a href=\"{target}\">{label ?? target}</a>";

    [Theory]
    [InlineData("> a\n> > b\nc", "<blockquote>a<blockquote>b</blockquote></blockquote>c")]
    [InlineData("  >  a\n>", "<blockquote> a\n</blockquote>")]
    [InlineData(">", "<blockquote></blockquote>")]
    [InlineData(">>>>>>>>>>x", "<blockquote><blockquote><blockquote><blockquote><blockquote><blockquote><blockquote><blockquote>&gt;&gt;x</blockquote></blockquote></blockquote></blockquote></blockquote></blockquote></blockquote></blockquote>")]
    [InlineData("a ", "a ")]
    public void Quotations_Nest_And_Close(string text, string inner) => Assert.Equal(Open + inner + "</div>", Html(text));

    [Fact]
    public void Text_Before_Between_And_After_Addresses_Is_Kept()
    {
        Assert.Equal(
            Open + "a " + Link("https://www.x.org", "www.x.org") + " b " + Link("mailto:c@d.org", "c@d.org") + " e " + Link("http://f.org") + " g</div>",
            Html("a www.x.org b c@d.org e http://f.org g"));
    }

    [Theory]
    // What only looks like the start of an address stays text, every character of it.
    [InlineData("www. x", "www. x")]
    [InlineData("http:// x", "http:// x")]
    [InlineData("xwww.x.org", "xwww.x.org")]
    [InlineData("a@b x", "a@b x")]
    [InlineData("@x.org", "@x.org")]
    [InlineData("a@.or", "a@.or")]
    [InlineData("a@b.c", "a@b.c")]
    [InlineData("a@bbb.1", "a@bbb.1")]
    [InlineData("a@bbbb-", "a@bbbb-")]
    public void What_Is_Not_An_Address_Stays_As_It_Was(string text, string inner) => Assert.Equal(Open + inner + "</div>", Html(text));

    [Theory]
    [InlineData("a@bb.c", "a@bb.c", "")]
    [InlineData("a@bb.cc.-.", "a@bb.cc", ".-.")]
    [InlineData("a@b.org@", "a@b.org", "@")]
    public void A_Mail_Address_Ends_Where_Its_Domain_Does(string text, string address, string rest) =>
        Assert.Equal(Open + Link("mailto:" + address, address) + rest + "</div>", Html(text));

    [Fact]
    public void The_Parts_Of_An_Address_Are_Bounded()
    {
        var local = new string('l', 64);
        var domain = new string('d', 250) + ".org"; // 254 characters
        var url = "https://x.org/" + new string('u', 2048 - "https://x.org/".Length);

        Assert.Equal(Open + Link("mailto:" + local + "@x.org", local + "@x.org") + "</div>", Html(local + "@x.org"));
        Assert.Equal(Open + "l" + Link("mailto:" + local + "@x.org", local + "@x.org") + "</div>", Html("l" + local + "@x.org"));
        Assert.Equal(Open + Link("mailto:a@" + domain, "a@" + domain) + "</div>", Html("a@" + domain));
        Assert.Equal(Open + Link("mailto:a@d" + domain[..^1], "a@d" + domain[..^1]) + "g</div>", Html("a@d" + domain)); // the 255th character is not part of it
        Assert.Equal(Open + Link(url) + "u</div>", Html(url + "u"));
    }

    [Fact]
    public void A_Text_At_The_Limit_Is_Not_Cut()
    {
        Assert.Equal(Open + "abc</div>", PlainTextHtml.ToHtml("abc", out var whole, 3));
        Assert.False(whole);
        Assert.Equal(Open + "ab</div>", PlainTextHtml.ToHtml("abc", out var cut, 2));
        Assert.True(cut);
    }
}
