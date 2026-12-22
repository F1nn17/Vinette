using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// The corpus of tests/corpus (VIN-315): messages in the shapes of Outlook, Thunderbird, Apple Mail and Gmail, all of them made by tests/corpus/generate.cs.
/// Unlike <see cref="FixtureTests"/> (what MimeKit reads) these go through the product: the parser, the sanitizer of the shown HTML, the signature check,
/// the finder of the encrypted part and the calendar reader.
/// </summary>
public class CorpusTests
{
    private sealed record Attachment(string Name, string ContentType);

    private sealed record Invitation(string Method, string Uid, string Summary, DateTimeOffset Start, string Status);

    private sealed record Letter(
        string File,
        string Subject,
        string From,
        string[] TextContains,
        string[] HtmlContains,
        Attachment[] Attachments,
        string[] InlineContentIds,
        int BlockedExternal,
        string? Signature,
        string? Pgp,
        Invitation? Invitation);

    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "corpus");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static Letter[] Manifest() => JsonSerializer.Deserialize<Letter[]>(File.ReadAllText(Path.Combine(Dir, "manifest.json")), JsonOptions)!;

    public static TheoryData<string> Files() => [.. Manifest().Select(l => l.File)];

    [Fact]
    public void Manifest_lists_every_message_of_the_corpus() =>
        Assert.Equal(Directory.GetFiles(Dir, "*.eml").Select(Path.GetFileName).Order(), Manifest().Select(l => l.File).Order());

    [Theory]
    [MemberData(nameof(Files))]
    public async Task The_message_is_read_and_shown_as_described(string file)
    {
        var expected = Manifest().Single(l => l.File == file);
        var source = await File.ReadAllBytesAsync(Path.Combine(Dir, file), TestContext.Current.CancellationToken);

        var parsed = await new MimeMessageParser().ParseAsync(new MemoryStream(source), TestContext.Current.CancellationToken);

        Assert.Equal(expected.Subject, parsed.Subject);
        Assert.Equal(expected.From, parsed.From?.Address);
        Assert.All(expected.TextContains, fragment => Assert.Contains(fragment, parsed.Text ?? string.Empty, StringComparison.Ordinal));
        Assert.Equal(expected.Attachments, parsed.Attachments.Select(a => new Attachment(a.FileName, a.ContentType)));
        Assert.Equal(expected.InlineContentIds, parsed.InlineParts.Select(p => p.ContentId));

        // What the reader sees: the cleaned HTML keeps the words and loses everything that loads or runs.
        var shown = new MessageHtmlSanitizer().Sanitize(parsed.Html);
        Assert.False(shown.Rejected);
        Assert.Equal(expected.BlockedExternal, shown.BlockedExternalResources);
        Assert.All(expected.HtmlContains, fragment => Assert.Contains(fragment, shown.Html, StringComparison.Ordinal));
        Assert.DoesNotContain("<script", shown.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tracker.example.net", shown.Html, StringComparison.Ordinal);

        using var authority = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(Dir, "smime-ca.cer"));
        var signature = await new SmimeSignatureChecker([authority]).CheckAsync(source, parsed.From?.Address, TestContext.Current.CancellationToken);
        Assert.Equal(expected.Signature, signature?.Status.ToString());
        if (expected.Signature is not null)
        {
            Assert.True(signature!.AddressMatches);
        }

        var payload = await new PgpPayloadReader().FindAsync(source, TestContext.Current.CancellationToken);
        Assert.Equal(expected.Pgp, payload?.Kind);

        if (expected.Invitation is { } invitation)
        {
            // The way the invitation is read for the card in a message: the calendar part is taken out as an attachment and parsed.
            var part = parsed.Attachments.Single(a => a.ContentType == "text/calendar");
            var content = await new MimeMessageParser().ExtractAttachmentAsync(new MemoryStream(source), part.PartId, TestContext.Current.CancellationToken);
            var calendar = ICalCodec.Parse(Encoding.UTF8.GetString(content!.Content));
            Assert.NotNull(calendar);
            Assert.Equal(invitation.Method, calendar.Method);
            var meeting = Assert.Single(calendar.Events);
            Assert.Equal((invitation.Uid, invitation.Summary, invitation.Start, invitation.Status), (meeting.Uid, meeting.Summary, meeting.Start.ToUniversalTime(), meeting.Status));
        }
    }
}
