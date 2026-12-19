using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MimeKit;
using MimeKit.Cryptography;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>The S/MIME signature check (VIN-227): the certificates are made here, no key or certificate is kept in the repository.</summary>
public sealed class SmimeSignatureCheckerTests
{
    private sealed record Authority(X509Certificate2 Certificate);

    private static Authority NewAuthority(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyCertSign | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.CrlSign, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        return new Authority(X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable));
    }

    private static X509Certificate2 Issue(Authority authority, string name, string address, DateTimeOffset? notAfter = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}, E={address}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.4")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(address);
        request.CertificateExtensions.Add(san.Build());
        using var created = request.Create(authority.Certificate, DateTimeOffset.UtcNow.AddDays(-1), notAfter ?? DateTimeOffset.UtcNow.AddYears(1), RandomNumberGenerator.GetBytes(8));
        using var withKey = created.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static MimeMessage Message(string from) => new()
    {
        From = { MailboxAddress.Parse(from) },
        To = { MailboxAddress.Parse("bob@vinette.test") },
        Subject = "Signed",
    };

    private static byte[] Detached(X509Certificate2 signer, string from, string text = "Hello, signed.")
    {
        var message = Message(from);
        using var context = new TemporarySecureMimeContext();
        message.Body = MultipartSigned.Create(context, new CmsSigner(signer), new TextPart("plain") { Text = text });
        return Bytes(message);
    }

    private static byte[] Opaque(X509Certificate2 signer, string from)
    {
        var message = Message(from);
        using var context = new TemporarySecureMimeContext();
        message.Body = ApplicationPkcs7Mime.Sign(context, new CmsSigner(signer), new TextPart("plain") { Text = "Hello, opaque." });
        return Bytes(message);
    }

    private static byte[] Bytes(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    [Fact]
    public async Task A_signature_by_a_trusted_certificate_is_valid_and_names_the_signer()
    {
        var ca = NewAuthority("Test CA");
        var signer = Issue(ca, "Alice", "alice@vinette.test");
        var checker = new SmimeSignatureChecker([ca.Certificate]);

        var result = await checker.CheckAsync(Detached(signer, "alice@vinette.test"), "alice@vinette.test", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(SignatureStatus.Valid, result.Status);
        Assert.Equal("alice@vinette.test", result.SignerAddress);
        Assert.True(result.AddressMatches);
    }

    [Fact]
    public async Task An_opaque_signature_is_checked_too()
    {
        var ca = NewAuthority("Test CA");
        var signer = Issue(ca, "Alice", "alice@vinette.test");
        var checker = new SmimeSignatureChecker([ca.Certificate]);

        var result = await checker.CheckAsync(Opaque(signer, "alice@vinette.test"), "alice@vinette.test", CancellationToken.None);

        Assert.Equal(SignatureStatus.Valid, result?.Status);
    }

    [Fact]
    public async Task A_certificate_from_an_authority_nobody_trusts_is_untrusted()
    {
        var trusted = NewAuthority("Trusted CA");
        var stranger = NewAuthority("Stranger CA");
        var signer = Issue(stranger, "Mallory", "mallory@vinette.test");
        var checker = new SmimeSignatureChecker([trusted.Certificate]);

        var result = await checker.CheckAsync(Detached(signer, "mallory@vinette.test"), "mallory@vinette.test", CancellationToken.None);

        Assert.Equal(SignatureStatus.Untrusted, result?.Status);
    }

    [Fact]
    public async Task A_message_changed_after_signing_is_invalid()
    {
        var ca = NewAuthority("Test CA");
        var signer = Issue(ca, "Alice", "alice@vinette.test");
        var checker = new SmimeSignatureChecker([ca.Certificate]);
        var signed = Detached(signer, "alice@vinette.test", "Pay 100 to account A.");
        var changed = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(signed).Replace("Pay 100 to account A.", "Pay 100 to account B.", StringComparison.Ordinal));

        var result = await checker.CheckAsync(changed, "alice@vinette.test", CancellationToken.None);

        Assert.Equal(SignatureStatus.Invalid, result?.Status);
    }

    [Fact]
    public async Task An_expired_certificate_is_not_confirmed()
    {
        var ca = NewAuthority("Test CA");
        var signer = Issue(ca, "Alice", "alice@vinette.test", DateTimeOffset.UtcNow.AddMinutes(-5));
        var checker = new SmimeSignatureChecker([ca.Certificate]);

        var result = await checker.CheckAsync(Detached(signer, "alice@vinette.test"), "alice@vinette.test", CancellationToken.None);

        Assert.NotEqual(SignatureStatus.Valid, result?.Status);
    }

    [Fact]
    public async Task A_valid_signature_by_somebody_elses_address_is_flagged_as_not_matching_the_sender()
    {
        var ca = NewAuthority("Test CA");
        var signer = Issue(ca, "Alice", "alice@vinette.test");
        var checker = new SmimeSignatureChecker([ca.Certificate]);

        var result = await checker.CheckAsync(Detached(signer, "boss@vinette.test"), "boss@vinette.test", CancellationToken.None);

        Assert.Equal(SignatureStatus.Valid, result?.Status);
        Assert.False(result!.AddressMatches);
    }

    [Fact]
    public async Task A_message_that_is_not_signed_gives_nothing()
    {
        var ca = NewAuthority("Test CA");
        var checker = new SmimeSignatureChecker([ca.Certificate]);
        var message = Message("alice@vinette.test");
        message.Body = new TextPart("plain") { Text = "Hi" };

        Assert.Null(await checker.CheckAsync(Bytes(message), "alice@vinette.test", CancellationToken.None));
    }

    [Fact]
    public async Task Without_trusted_certificates_nothing_is_checked()
    {
        var ca = NewAuthority("Test CA");
        var signer = Issue(ca, "Alice", "alice@vinette.test");
        var checker = new SmimeSignatureChecker([]);

        Assert.False(checker.Enabled);
        Assert.Null(await checker.CheckAsync(Detached(signer, "alice@vinette.test"), "alice@vinette.test", CancellationToken.None));
    }

    [Fact]
    public async Task A_broken_signature_part_is_invalid_not_a_crash()
    {
        var ca = NewAuthority("Test CA");
        var checker = new SmimeSignatureChecker([ca.Certificate]);
        const string eml = "From: a@vinette.test\r\nTo: b@vinette.test\r\nSubject: x\r\nMIME-Version: 1.0\r\nContent-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nHi\r\n--b\r\nContent-Type: application/pkcs7-signature; name=smime.p7s\r\nContent-Transfer-Encoding: base64\r\n\r\nAAAA\r\n--b--\r\n";

        var result = await checker.CheckAsync(System.Text.Encoding.ASCII.GetBytes(eml), "a@vinette.test", CancellationToken.None);

        Assert.Equal(SignatureStatus.Invalid, result?.Status);
    }
}
