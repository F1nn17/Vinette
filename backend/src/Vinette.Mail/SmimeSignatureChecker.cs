using System.Security.Cryptography.X509Certificates;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Pkix;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>
/// Checks the S/MIME signature of a message with MimeKit (VIN-227, ADR-0027): the detached form (<c>multipart/signed</c>) and the opaque one
/// (<c>application/pkcs7-mime; smime-type=signed-data</c>). The certificates that make a signature trusted are given by the administrator; revocation is
/// not looked up (it would mean a call to the internet for every message). Nothing is kept: the certificates of the signer live as long as the check.
/// </summary>
public sealed class SmimeSignatureChecker : ISignatureChecker
{
    private readonly X509Certificate2[] roots;
    private readonly X509Certificate2[] intermediates;

    /// <summary>The checker. Self-signed certificates among <paramref name="trusted"/> are the trust anchors, the others help to build the chain.</summary>
    public SmimeSignatureChecker(IEnumerable<X509Certificate2> trusted)
    {
        ArgumentNullException.ThrowIfNull(trusted);
        var all = trusted.ToArray();
        roots = [.. all.Where(c => c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData))];
        intermediates = [.. all.Except(roots)];
    }

    public bool Enabled => roots.Length > 0;

    public async Task<SignatureCheck?> CheckAsync(byte[] source, string? fromAddress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enabled)
        {
            return null;
        }

        // The context first: MimeKit.Cryptography registers its entity types (multipart/signed, application/pkcs7-signature) when the assembly is first used, so a message parsed before that
        // came out as a plain multipart and was reported as "not signed" (the first check after the start of the process).
        using var context = new TrustedContext(roots, intermediates);
        MimeMessage message;
        try
        {
            using var stream = new MemoryStream(source, writable: false);
            message = await MimeMessage.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            DigitalSignatureCollection? signatures = message.Body switch
            {
                MultipartSigned signed when signed.Count == 2 && signed[1] is ApplicationPkcs7Signature => await signed.VerifyAsync(context, cancellationToken).ConfigureAwait(false),
                ApplicationPkcs7Mime { SecureMimeType: SecureMimeType.SignedData } opaque => opaque.Verify(context, out _, cancellationToken),
                _ => null,
            };
            return signatures is null ? null : Summarize(signatures, fromAddress);
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or IOException or System.Security.Cryptography.CryptographicException or Org.BouncyCastle.Cms.CmsException or Org.BouncyCastle.Asn1.Asn1Exception or DigitalSignatureVerifyException or ArgumentException)
        {
            // A signature that cannot even be read (bad ASN.1, unknown algorithm): not a valid one.
            return new SignatureCheck(SignatureStatus.Invalid, null, null, false);
        }
    }

    private static SignatureCheck Summarize(DigitalSignatureCollection signatures, string? fromAddress)
    {
        if (signatures.Count == 0)
        {
            return new SignatureCheck(SignatureStatus.Invalid, null, null, false);
        }

        // The worst of the signatures decides.
        var status = SignatureStatus.Valid;
        string? name = null;
        string? address = null;
        foreach (var signature in signatures)
        {
            var one = StatusOf(signature);
            if (one > status)
            {
                status = one;
            }

            name ??= signature.SignerCertificate?.Name;
            address ??= signature.SignerCertificate?.Email;
        }

        var matches = !string.IsNullOrEmpty(address) && !string.IsNullOrEmpty(fromAddress) && string.Equals(address, fromAddress, StringComparison.OrdinalIgnoreCase);
        return new SignatureCheck(status, name, address, matches);
    }

    private static SignatureStatus StatusOf(IDigitalSignature signature)
    {
        try
        {
            signature.Verify();
            return SignatureStatus.Valid;
        }
        catch (DigitalSignatureVerifyException)
        {
        }

        // Does the signature fit the message, whatever the certificate? Then it is only "not confirmed", and not "changed".
        try
        {
            signature.Verify(true);
            return SignatureStatus.Untrusted;
        }
        catch (DigitalSignatureVerifyException)
        {
            return SignatureStatus.Invalid;
        }
    }

    /// <summary>A context whose anchors and intermediates are the administrator's; nothing leaves the process (no revocation lookups).</summary>
    private sealed class TrustedContext : TemporarySecureMimeContext
    {
        private readonly HashSet<TrustAnchor> anchors;
        private readonly List<Org.BouncyCastle.X509.X509Certificate> inner;

        public TrustedContext(X509Certificate2[] roots, X509Certificate2[] intermediates)
        {
            CheckCertificateRevocation = false;
            anchors = [.. roots.Select(r => new TrustAnchor(Org.BouncyCastle.Security.DotNetUtilities.FromX509Certificate(r), null))];
            inner = [];
            foreach (var c in intermediates)
            {
                inner.Add(Org.BouncyCastle.Security.DotNetUtilities.FromX509Certificate(c));
            }
        }

        protected override HashSet<TrustAnchor> GetTrustedAnchors() => anchors;

        protected override Org.BouncyCastle.Utilities.Collections.IStore<Org.BouncyCastle.X509.X509Certificate> GetIntermediateCertificates()
            => Org.BouncyCastle.Utilities.Collections.CollectionUtilities.CreateStore(inner);
    }
}
