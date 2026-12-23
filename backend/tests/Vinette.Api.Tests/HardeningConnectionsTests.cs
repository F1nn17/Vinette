using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Vinette.Api.Configuration;

namespace Vinette.Api.Tests;

/// <summary>The profile refuses unprotected connections to other machines (VIN-334, ASVS 12.3.1-12.3.4, 13.2.1).</summary>
public sealed class HardeningConnectionsTests
{
    private static readonly string Secret = "pw-" + Guid.NewGuid().ToString("N");

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(params (string Key, string Value)[] settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
            .Build();
        return new HardeningConnectionsValidator(configuration).Validate(null, new HardeningOptions { Enabled = true });
    }

    [Theory]
    [InlineData("Imap:Security=None")]
    [InlineData("Smtp:Security=None")]
    [InlineData("Imap:AllowInvalidCertificate=true")]
    [InlineData("Smtp:AllowInvalidCertificate=true")]
    [InlineData("Imap:SkipCertificateRevocationCheck=true")]
    [InlineData("Smtp:SkipCertificateRevocationCheck=true")]
    public void An_Unprotected_Mail_Server_Elsewhere_Is_Refused(string setting)
    {
        var (key, value) = (setting.Split('=')[0], setting.Split('=')[1]);
        var section = key.Split(':')[0];

        var result = Validate(($"{section}:Host", "mail.example.org"), (key, value));

        Assert.True(result.Failed);
        Assert.Contains(key, result.FailureMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void The_Machine_Itself_Needs_No_Tls(string host) =>
        Assert.True(Validate(("Imap:Host", host), ("Imap:Security", "None"), ("Smtp:Host", host), ("Smtp:Security", "None"), ("Redis:ConnectionString", host.Contains(':') ? "[::1]:6379" : host + ":6379")).Succeeded);

    [Fact]
    public void The_Revocation_Check_May_Be_Skipped_For_The_Machine_Itself() =>
        Assert.True(Validate(("Imap:Host", "localhost"), ("Imap:SkipCertificateRevocationCheck", "true")).Succeeded);

    [Fact]
    public void Filters_Count_Only_When_They_Are_On_And_Use_The_Mail_Host_By_Default()
    {
        (string, string)[] settings = [("Imap:Host", "mail.example.org"), ("Filters:Security", "None")];

        Assert.True(Validate(settings).Succeeded);
        Assert.True(Validate([.. settings, ("Filters:Enabled", "true")]).Failed);
    }

    [Fact]
    public void A_Skipped_Revocation_Check_Of_The_Filters_Is_Refused_Elsewhere() =>
        Assert.True(Validate(("Imap:Host", "mail.example.org"), ("Filters:Enabled", "true"), ("Filters:SkipCertificateRevocationCheck", "true")).Failed);

    [Theory]
    [InlineData("redis:6379,password={0},ssl=true,checkCertificateRevocation=false", true)]
    [InlineData("redis:6379,password={0},ssl=true,checkCertificateRevocation=true", false)]
    [InlineData("localhost:6379,checkCertificateRevocation=false", false)]
    [InlineData("redis:6379", true)]
    [InlineData("redis:6379,ssl=true", true)]
    [InlineData("redis:6379,password={0}", true)]
    [InlineData("localhost:6379,redis:6379", true)]
    [InlineData("redis:6379,password={0},ssl=true", false)]
    [InlineData("localhost:6379", false)]
    public void Redis_Elsewhere_Needs_Tls_And_A_Password(string connection, bool refused)
    {
        var result = Validate(("Redis:ConnectionString", string.Format(System.Globalization.CultureInfo.InvariantCulture, connection, Secret)));

        Assert.Equal(refused, result.Failed);
        Assert.DoesNotContain(Secret, result.FailureMessage ?? string.Empty, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://otel.example.org:4317", true)]
    [InlineData("https://otel.example.org:4317", false)]
    [InlineData("http://localhost:4317", false)]
    public void Traces_Do_Not_Leave_The_Machine_Over_Http(string endpoint, bool refused) =>
        Assert.Equal(refused, Validate(("Tracing:OtlpEndpoint", endpoint)).Failed);

    [Theory]
    [InlineData("http://idp.example.org/realms/x", true)]
    [InlineData("http://localhost:8180/realms/x", false)]
    public void An_Identity_Provider_Elsewhere_Is_Not_Reached_Over_Http(string authority, bool refused) =>
        Assert.Equal(refused, Validate(("Auth:Mode", "Oidc"), ("Auth:Oidc:Authority", authority), ("Auth:Oidc:AllowInsecureMetadata", "true")).Failed);

    [Fact]
    public void Without_The_Profile_Nothing_Is_Refused()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Imap:Host", "mail.example.org"), new("Imap:Security", "None")])
            .Build();

        Assert.True(new HardeningConnectionsValidator(configuration).Validate(null, new HardeningOptions()).Succeeded);
    }

    [Fact]
    public void The_Application_Does_Not_Start() =>
        StartupFailure.AssertOptionsInvalid(b => b
            .UseSetting("Hardening:Enabled", "true")
            .UseSetting("TwoFactor:Enabled", "true")
            .UseSetting("Imap:Host", "mail.example.org")
            .UseSetting("Imap:Security", "None"));
}
