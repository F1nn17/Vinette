using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// An encrypted or signed body made in the browser goes into the mail exactly as it is (VIN-264, RFC 3156): a signature is over the bytes of the first part, so the
/// composer must not touch them; and only a real PGP/MIME entity is let in, since its headers would become headers of the mail. The armor here is not a real message.
/// </summary>
public sealed class PgpMimeComposerTests
{
    private static readonly MimeMessageComposer Composer = new();

    private const string Armor = "-----BEGIN PGP MESSAGE-----\r\n\r\nwcBMA0000000000000000000000\r\n=abcd\r\n-----END PGP MESSAGE-----";

    private const string Encrypted =
        "Content-Type: multipart/encrypted; protocol=\"application/pgp-encrypted\"; boundary=\"vinette-enc\"\r\n\r\n"
        + "--vinette-enc\r\nContent-Type: application/pgp-encrypted\r\n\r\nVersion: 1\r\n"
        + "--vinette-enc\r\nContent-Type: application/octet-stream; name=\"encrypted.asc\"\r\nContent-Disposition: inline; filename=\"encrypted.asc\"\r\n\r\n" + Armor + "\r\n"
        + "--vinette-enc--\r\n";

    private const string SignedPart = "Content-Type: multipart/mixed; boundary=\"inner\"\r\n\r\n--inner\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\nSGVsbG8=\r\n--inner\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"a.bin\"\r\nContent-Transfer-Encoding: base64\r\n\r\nAAECAw==\r\n--inner--";

    private const string Signed =
        "Content-Type: multipart/signed; protocol=\"application/pgp-signature\"; micalg=pgp-sha256; boundary=\"vinette-sig\"\r\n\r\n"
        + "--vinette-sig\r\n" + SignedPart + "\r\n"
        + "--vinette-sig\r\nContent-Type: application/pgp-signature; name=\"signature.asc\"\r\n\r\n-----BEGIN PGP SIGNATURE-----\r\n\r\nabcd\r\n-----END PGP SIGNATURE-----\r\n"
        + "--vinette-sig--\r\n";

    private const string SmimeSigned =
        "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256; boundary=\"vinette-sm\"\r\n\r\n"
        + "--vinette-sm\r\n" + SignedPart + "\r\n"
        + "--vinette-sm\r\nContent-Type: application/pkcs7-signature; name=\"smime.p7s\"\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"smime.p7s\"\r\n\r\nMIIBAAYJKoZIhvcNAQcC\r\n"
        + "--vinette-sm--\r\n";

    [Fact]
    public void An_smime_signed_body_goes_out_as_it_is_too()
    {
        var wire = Wire(Composer.Compose(Message(SmimeSigned)));

        Assert.Contains("\r\n" + SignedPart + "\r\n--vinette-sm\r\n", wire, StringComparison.Ordinal);
        Assert.Contains("protocol=\"application/pkcs7-signature\"", wire, StringComparison.Ordinal);
    }

    [Fact]
    public void An_smime_signature_must_be_a_pkcs7_signature_and_the_protocol_must_say_so()
    {
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(SmimeSigned.Replace("Content-Type: application/pkcs7-signature", "Content-Type: text/plain", StringComparison.Ordinal))));
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(SmimeSigned.Replace("protocol=\"application/pkcs7-signature\"", "protocol=\"text/plain\"", StringComparison.Ordinal))));
    }

    private static OutgoingMessage Message(string? pgp, string? text = null, IReadOnlyList<OutgoingAttachment>? files = null) =>
        new(new MailAddressInfo("Me", "me@vinette.test"), [new MailAddressInfo("Anna", "anna@example.org")], [], [], "Hello", text, null, files ?? [], PgpMime: pgp);

    private static string Wire(ComposedMessage composed) => Encoding.ASCII.GetString(composed.Raw.Span);

    [Fact]
    public void An_encrypted_body_goes_out_as_it_is_under_the_headers_of_the_mail()
    {
        var wire = Wire(Composer.Compose(Message(Encrypted)));

        Assert.Contains("Subject: Hello\r\n", wire, StringComparison.Ordinal);
        Assert.Contains("multipart/encrypted", wire, StringComparison.Ordinal);
        Assert.EndsWith("\r\n\r\n" + Encrypted.Split("\r\n\r\n", 2)[1], wire, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_signed_part_is_not_changed_by_a_single_byte_and_the_reader_finds_the_same_text()
    {
        var wire = Composer.Compose(Message(Signed));

        Assert.Contains("\r\n" + SignedPart + "\r\n--vinette-sig\r\n", Wire(wire), StringComparison.Ordinal);
        var found = await new PgpPayloadReader().FindAsync(wire.Raw.ToArray(), TestContext.Current.CancellationToken);
        Assert.Equal("signed", found?.Kind);
        Assert.Equal(SignedPart, found!.SignedText); // what the browser signed is what the reader will check
    }

    [Fact]
    public async Task An_encrypted_body_is_found_again_by_the_reader()
    {
        var wire = Composer.Compose(Message(Encrypted));

        var found = await new PgpPayloadReader().FindAsync(wire.Raw.ToArray(), TestContext.Current.CancellationToken);

        Assert.Equal("encrypted", found?.Kind);
        Assert.True(found!.Mime);
    }

    [Fact]
    public void Text_or_files_beside_an_encrypted_body_are_refused()
    {
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(Encrypted, text: "plain")));
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(Encrypted, files: [new OutgoingAttachment("a.txt", "text/plain", new byte[] { 1 })])));
    }

    [Fact]
    public void A_header_that_would_become_a_header_of_the_mail_is_refused()
    {
        var sneaky = Encrypted.Replace("Content-Type: multipart/encrypted", "Bcc: spy@example.org\r\nContent-Type: multipart/encrypted", StringComparison.Ordinal);

        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(sneaky)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Content-Type: text/plain\r\n\r\nhello")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nx\r\n--b\r\nContent-Type: text/plain\r\n\r\ny\r\n--b--\r\n")]
    [InlineData("Content-Type: multipart/encrypted; protocol=\"application/pgp-encrypted\"; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nx\r\n--b\r\nContent-Type: text/plain\r\n\r\ny\r\n--b--\r\n")]
    public void Anything_that_is_not_a_pgp_mime_entity_is_refused(string body)
    {
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(body)));
    }

    [Fact]
    public void A_body_with_bare_line_feeds_or_eight_bit_text_is_refused()
    {
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(Encrypted.Replace("\r\n", "\n", StringComparison.Ordinal))));
        _ = Assert.Throws<ArgumentException>(() => Composer.Compose(Message(Encrypted.Replace("Version: 1", "Версия: 1", StringComparison.Ordinal))));
    }
}
