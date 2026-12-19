using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography.X509Certificates;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Smime" section: the check of S/MIME signatures in received mail (VIN-227, ADR-0027). The administrator names the certificates that make a signer
/// trusted: a PEM file with the root certificates of the authorities (and, if the signers' certificates do not carry them, their intermediate certificates).
/// Vinette keeps no keys or certificates of users, and neither decrypts nor signs; it only tells the reader whether a signature fits and whom it is from.
/// Revocation lists are not looked up.
/// </summary>
public sealed class SmimeOptions : IValidatableObject
{
    public const string SectionName = "Smime";

    /// <summary>Whether signatures are checked. Off by default: it needs the file below.</summary>
    public bool Enabled { get; set; }

    /// <summary>The PEM file with the trusted certificates (self-signed ones are the roots, the others are used to build the chain). Read at start.</summary>
    public string? TrustedCertificatesPath { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(TrustedCertificatesPath) || !File.Exists(TrustedCertificatesPath))
        {
            yield return new ValidationResult("TrustedCertificatesPath must be an existing PEM file with the trusted certificates.", [nameof(TrustedCertificatesPath)]);
            yield break;
        }

        string? problem = null;
        try
        {
            var found = LoadTrusted(TrustedCertificatesPath);
            if (!found.Any(c => c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)))
            {
                problem = "TrustedCertificatesPath holds no root (self-signed) certificate, so no signature could be trusted.";
            }
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            problem = "TrustedCertificatesPath cannot be read as a PEM file of certificates.";
        }

        if (problem is not null)
        {
            yield return new ValidationResult(problem, [nameof(TrustedCertificatesPath)]);
        }
    }

    /// <summary>The certificates of the PEM file.</summary>
    public static X509Certificate2Collection LoadTrusted(string path)
    {
        var all = new X509Certificate2Collection();
        all.ImportFromPemFile(path);
        return all;
    }
}
