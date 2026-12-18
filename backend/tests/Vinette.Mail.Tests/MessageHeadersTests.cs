using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>The header lines a reader may look at, and the unsubscribe offer read from a mail.</summary>
public class MessageHeadersTests
{
    private static readonly MimeMessageParser Parser = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MemoryStream Mail(string text) => new(Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n", StringComparison.Ordinal)));

    [Fact]
    public async Task The_Headers_Come_As_Decoded_Text_In_Their_Order()
    {
        var headers = await Parser.ReadHeadersAsync(Mail("From: Anna <anna@example.org>\nSubject: =?utf-8?B?0J/RgNC40LLQtdGC?=\nX-Test: one\n  two\n\nbody <script>alert(1)</script>\n"), Token);

        Assert.Equal(["From", "Subject", "X-Test"], headers.Select(h => h.Name));
        Assert.Equal("Привет", headers[1].Value);
        Assert.DoesNotContain("script", string.Concat(headers.Select(h => h.Value)), StringComparison.Ordinal); // only the headers are read
    }

    [Fact]
    public async Task Too_Many_And_Too_Long_Headers_Are_Cut()
    {
        var many = string.Concat(Enumerable.Range(0, IMessageParser.MaxHeaders + 50).Select(i => $"X-H{i}: v\n"));

        var headers = await Parser.ReadHeadersAsync(Mail(many + "X-Long: " + new string('a', IMessageParser.MaxHeaderChars * 2) + "\n\nbody"), Token);

        Assert.Equal(IMessageParser.MaxHeaders, headers.Count);
        Assert.All(headers, h => Assert.True(h.Value.Length <= IMessageParser.MaxHeaderChars));
    }

    [Fact]
    public async Task Something_That_Is_Not_A_Mail_Has_No_Headers_And_No_Error()
    {
        Assert.Empty(await Parser.ReadHeadersAsync(new MemoryStream(), Token));
    }

    [Fact]
    public async Task The_Unsubscribe_Offer_Is_Read_From_The_Fixture()
    {
        var mail = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "21-list-unsubscribe.eml"), Token);

        var parsed = await Parser.ParseAsync(new MemoryStream(mail), Token);

        Assert.NotNull(parsed.Unsubscribe);
        Assert.True(parsed.Unsubscribe.OneClick);
        Assert.Equal("https://lists.example.org/u/abc123", parsed.Unsubscribe.Links.Single().AbsoluteUri);
        Assert.Equal("leave@lists.example.org", parsed.Unsubscribe.Mail?.Address);
        Assert.Equal("unsubscribe abc123", parsed.Unsubscribe.Mail?.Subject);
    }

    [Fact]
    public async Task A_Mail_Without_The_Header_Offers_Nothing()
    {
        var parsed = await Parser.ParseAsync(Mail("From: a@b.example\nSubject: x\n\nbody"), Token);

        Assert.Null(parsed.Unsubscribe);
    }

    [Fact]
    public void The_Unsubscribe_Mail_Is_A_Short_Plain_Mail_To_The_List_Address_Only()
    {
        var composed = new MimeMessageComposer().ComposeUnsubscribe(new UnsubscribeRequest(new MailAddressInfo(string.Empty, "alice@vinette.test"), new UnsubscribeMail("leave@lists.example.org", "unsubscribe abc", null)));

        var text = Encoding.UTF8.GetString(composed.Raw.Span);
        Assert.Equal(["leave@lists.example.org"], composed.Envelope.Recipients);
        Assert.Equal("alice@vinette.test", composed.Envelope.From);
        Assert.Contains("Subject: unsubscribe abc", text, StringComparison.Ordinal);
        Assert.Contains("To: leave@lists.example.org", text, StringComparison.Ordinal);
    }
}
