using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>Finding the OpenPGP part of a message (VIN-226). The armor here is not a real message: the server only finds it, it never opens it.</summary>
public sealed class PgpPayloadReaderTests
{
    private const string Armor = "-----BEGIN PGP MESSAGE-----\n\nwcBMA0000000000000000000000\n=abcd\n-----END PGP MESSAGE-----";

    private static byte[] Eml(string headers, string body) => Encoding.ASCII.GetBytes("From: a@vinette.test\r\nTo: b@vinette.test\r\nSubject: s\r\nMIME-Version: 1.0\r\n" + headers + "\r\n\r\n" + body);

    private static readonly PgpPayloadReader Reader = new();

    [Fact]
    public async Task An_inline_encrypted_message_is_found_inside_the_text()
    {
        var found = await Reader.FindAsync(Eml("Content-Type: text/plain; charset=utf-8", "Hello,\r\n" + Armor.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\nBye"), TestContext.Current.CancellationToken);

        Assert.NotNull(found);
        Assert.Equal("encrypted", found.Kind);
        Assert.StartsWith("-----BEGIN PGP MESSAGE-----", found.Armored, StringComparison.Ordinal);
        Assert.EndsWith("-----END PGP MESSAGE-----", found.Armored, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', found.Armored);
        Assert.False(found.Mime);
    }

    [Fact]
    public async Task An_inline_cleartext_signature_is_found()
    {
        const string signed = "-----BEGIN PGP SIGNED MESSAGE-----\nHash: SHA256\n\nHi there\n-----BEGIN PGP SIGNATURE-----\n\nabcd\n=efgh\n-----END PGP SIGNATURE-----";

        var found = await Reader.FindAsync(Eml("Content-Type: text/plain", signed), TestContext.Current.CancellationToken);

        Assert.Equal("signed", found?.Kind);
        Assert.Contains("Hi there", found!.Armored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pgp_mime_encrypted_message_hands_over_the_second_part()
    {
        const string body = "--b\r\nContent-Type: application/pgp-encrypted\r\n\r\nVersion: 1\r\n--b\r\nContent-Type: application/octet-stream; name=encrypted.asc\r\n\r\n" + Armor + "\r\n--b--\r\n";

        var found = await Reader.FindAsync(Eml("Content-Type: multipart/encrypted; protocol=\"application/pgp-encrypted\"; boundary=\"b\"", body), TestContext.Current.CancellationToken);

        Assert.Equal("encrypted", found?.Kind);
        Assert.True(found!.Mime);
        Assert.StartsWith("-----BEGIN PGP MESSAGE-----", found.Armored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pgp_mime_signed_message_hands_over_the_signature_and_the_signed_text()
    {
        const string signature = "-----BEGIN PGP SIGNATURE-----\n\nabcd\n-----END PGP SIGNATURE-----";
        const string body = "--b\r\nContent-Type: text/plain\r\n\r\nSigned text\r\n--b\r\nContent-Type: application/pgp-signature; name=signature.asc\r\n\r\n" + signature + "\r\n--b--\r\n";

        var found = await Reader.FindAsync(Eml("Content-Type: multipart/signed; protocol=\"application/pgp-signature\"; micalg=pgp-sha256; boundary=\"b\"", body), TestContext.Current.CancellationToken);

        Assert.Equal("signed", found?.Kind);
        Assert.Contains("Signed text", found!.SignedText, StringComparison.Ordinal);
        Assert.Contains("\r\n", found.SignedText, StringComparison.Ordinal);
        Assert.StartsWith("-----BEGIN PGP SIGNATURE-----", found.Armored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plain_mail_has_no_pgp_part()
    {
        Assert.Null(await Reader.FindAsync(Eml("Content-Type: text/plain", "Just text."), TestContext.Current.CancellationToken));
        Assert.Null(await Reader.FindAsync(Eml("Content-Type: text/plain", "-----BEGIN PGP MESSAGE-----\nnever ends"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Something_that_is_not_a_mail_has_no_pgp_part()
    {
        Assert.Null(await Reader.FindAsync([], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"")]
    [InlineData("application/x-pkcs7-mime; smime-type=enveloped-data")]
    [InlineData("application/pkcs7-mime; name=\"smime.p7m\"")]
    public async Task An_smime_enveloped_message_hands_over_its_der_as_base64(string contentType)
    {
        var der = new byte[] { 0x30, 0x82, 0x01, 0x00, 1, 2, 3, 4, 5, 6, 7, 8 };
        var eml = Eml("Content-Type: " + contentType + "\r\nContent-Transfer-Encoding: base64", Convert.ToBase64String(der));

        var found = await Reader.FindAsync(eml, TestContext.Current.CancellationToken);

        Assert.Equal("smime-encrypted", found?.Kind);
        Assert.Equal(der, Convert.FromBase64String(found!.Armored));
        Assert.True(found.Mime);
    }

    [Theory]
    [InlineData("application/pkcs7-mime; smime-type=signed-data; name=\"smime.p7m\"")]
    [InlineData("application/pkcs7-mime; smime-type=certs-only; name=\"smime.p7c\"")]
    [InlineData("application/pkcs7-mime; smime-type=compressed-data")]
    [InlineData("application/pkcs7-mime")] // no type and no .p7m name: not known to be encrypted
    public async Task Other_smime_parts_are_not_handed_over(string contentType)
    {
        var eml = Eml("Content-Type: " + contentType + "\r\nContent-Transfer-Encoding: base64", "MAMCAQE=");

        Assert.Null(await Reader.FindAsync(eml, TestContext.Current.CancellationToken));
    }
}
