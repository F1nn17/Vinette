using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Vinette.Api.Configuration;

namespace Vinette.Api.Tests;

public sealed class SmimeOptionsTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("vinette-smime-").FullName;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static List<ValidationResult> Validate(SmimeOptions options) => [.. options.Validate(new ValidationContext(options))];

    private string Write(string name, string text)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Pem(bool root)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        if (root)
        {
            return certificate.ExportCertificatePem();
        }

        using var issuer = RSA.Create(2048);
        var other = new CertificateRequest("CN=Leaf", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var parentRequest = new CertificateRequest("CN=Parent", issuer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        parentRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var parent = parentRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var leaf = other.Create(parent, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), RandomNumberGenerator.GetBytes(8));
        return leaf.ExportCertificatePem();
    }

    [Fact]
    public void Off_is_valid_without_a_file() => Assert.Empty(Validate(new SmimeOptions()));

    [Fact]
    public void On_needs_an_existing_file()
    {
        Assert.NotEmpty(Validate(new SmimeOptions { Enabled = true }));
        Assert.NotEmpty(Validate(new SmimeOptions { Enabled = true, TrustedCertificatesPath = Path.Combine(directory, "missing.pem") }));
    }

    [Fact]
    public void A_file_that_is_not_certificates_is_refused() =>
        Assert.NotEmpty(Validate(new SmimeOptions { Enabled = true, TrustedCertificatesPath = Write("bad.pem", "not a certificate") }));

    [Fact]
    public void A_file_without_a_root_is_refused() =>
        Assert.NotEmpty(Validate(new SmimeOptions { Enabled = true, TrustedCertificatesPath = Write("leaf.pem", Pem(root: false)) }));

    [Fact]
    public void A_file_with_a_root_is_accepted() =>
        Assert.Empty(Validate(new SmimeOptions { Enabled = true, TrustedCertificatesPath = Write("root.pem", Pem(root: true)) }));
}
