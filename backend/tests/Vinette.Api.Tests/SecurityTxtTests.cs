using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Vinette.Api.Tests;

/// <summary>The organization's own <c>security.txt</c> in place of the file of the project (VIN-320, white-label).</summary>
public sealed class SecurityTxtTests : IDisposable
{
    private const string Path_ = "/.well-known/security.txt";

    private readonly string webRoot = Path.Combine(Path.GetTempPath(), "vinette-sectxt-" + Guid.NewGuid().ToString("N"));

    public SecurityTxtTests()
    {
        Directory.CreateDirectory(Path.Combine(webRoot, ".well-known"));
        File.WriteAllText(
            Path.Combine(webRoot, ".well-known", "security.txt"),
            "# about the project\nContact: https://project.example/report\nPolicy: https://project.example/policy\nExpires: 2027-12-01T00:00:00Z\n");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(webRoot, recursive: true);

    private WebApplicationFactory<Program> Build(params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => Configure(b, settings));

    private void Configure(IWebHostBuilder builder, (string Key, string Value)[] settings)
    {
        builder.UseSetting(WebHostDefaults.WebRootKey, webRoot);
        foreach (var (key, value) in settings)
        {
            builder.UseSetting(key, value);
        }
    }

    [Fact]
    public async Task Without_The_Setting_The_File_Of_The_Project_Is_Served()
    {
        using var factory = Build();

        var text = await factory.CreateClient().GetStringAsync(Path_, Token);

        Assert.Contains("Contact: https://project.example/report", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Own_Contact_Replaces_The_Whole_File_And_Keeps_Its_Expiry()
    {
        using var factory = Build(("SecurityTxt:Contact", "mailto:security@example.org"));

        var response = await factory.CreateClient().GetAsync(Path_, Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("Contact: mailto:security@example.org\nExpires: 2027-12-01T00:00:00Z\n", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Policy_Languages_And_Expiry_Can_Be_Set()
    {
        using var factory = Build(
            ("SecurityTxt:Contact", "https://example.org/report"),
            ("SecurityTxt:Policy", "https://example.org/policy"),
            ("SecurityTxt:PreferredLanguages", "de, en"),
            ("SecurityTxt:Expires", "2028-03-04T05:06:07+01:00"));

        var text = await factory.CreateClient().GetStringAsync(Path_, Token);

        Assert.Equal("Contact: https://example.org/report\nPolicy: https://example.org/policy\nExpires: 2028-03-04T04:06:07Z\nPreferred-Languages: de, en\n", text);
    }

    [Theory]
    [InlineData("SecurityTxt:Contact", "security@example.org")]
    [InlineData("SecurityTxt:Contact", "http://example.org/report")]
    [InlineData("SecurityTxt:Contact", "https://example.org/a\nPolicy: https://elsewhere.example")]
    [InlineData("SecurityTxt:Policy", "https://example.org/policy")] // without a contact it would be silently ignored
    public void A_Setting_That_Cannot_Be_Served_Stops_The_Start(string key, string value) =>
        StartupFailure.AssertOptionsInvalid(b => Configure(b, [(key, value)]));
}
