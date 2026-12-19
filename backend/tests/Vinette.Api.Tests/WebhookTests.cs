using System.Net;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Api.Tokens;

namespace Vinette.Api.Tests;

/// <summary>The rules of a webhook address, and that the server never connects to a private address (VIN-234).</summary>
public sealed class WebhookTests
{
    private sealed class FixedDns(params IPAddress[] addresses) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(addresses);
    }

    [Theory]
    [InlineData("https://hooks.example.org/in", true)]
    [InlineData("https://hooks.example.org:443/in?x=1", true)]
    [InlineData("http://hooks.example.org/in", false)]
    [InlineData("https://localhost/in", false)]
    [InlineData("https://app.localhost/in", false)]
    [InlineData("https://nas.local/in", false)]
    [InlineData("https://db.internal/in", false)]
    [InlineData("https://intranet/in", false)]
    [InlineData("https://127.0.0.1/in", false)]
    [InlineData("https://[::1]/in", false)]
    [InlineData("https://192.168.1.10/in", false)]
    [InlineData("https://169.254.169.254/latest", false)]
    [InlineData("https://user:pw@hooks.example.org/in", false)]
    [InlineData("https://hooks.example.org:8443/in", false)]
    [InlineData("https://hooks.example.org/in#frag", false)]
    [InlineData("ftp://hooks.example.org/in", false)]
    [InlineData("not an address", false)]
    [InlineData("", false)]
    public void Only_A_Public_Https_Address_Is_Accepted(string url, bool accepted) =>
        Assert.Equal(accepted, WebhookAddress.Validate(url, [443]) is not null);

    [Fact]
    public void The_Signature_Is_The_Hmac_Of_The_Time_And_The_Body()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        var signature = WebhookPayload.Sign("secret-for-test", "{}", now);

        Assert.StartsWith("t=1800000000,v1=", signature, StringComparison.Ordinal);
        Assert.Equal(signature, WebhookPayload.Sign("secret-for-test", "{}", now));
        Assert.NotEqual(signature, WebhookPayload.Sign("other-secret", "{}", now));
        Assert.NotEqual(signature, WebhookPayload.Sign("secret-for-test", "{ }", now));
    }

    [Fact]
    public async Task A_Name_That_Resolves_To_A_Private_Address_Is_Not_Connected_To()
    {
        using var sender = new GuardedWebhookSender(Options.Create(new WebhooksOptions { Enabled = true }), new FixedDns(IPAddress.Parse("10.1.2.3")), Options.Create(new ExternalImagesOptions()));

        var delivered = await sender.SendAsync(new Uri("https://hooks.example.org/in"), "{}", new Dictionary<string, string>(), TestContext.Current.CancellationToken);

        Assert.False(delivered);
    }

    [Theory]
    [InlineData("vnt_0123456789abcdef0123456789abcdef_01234567_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("vnt_short", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_Text_Of_A_Token_Is_Parsed_Strictly(string? text, bool valid) =>
        Assert.Equal(valid, AppTokenService.Parse(text, out _, out _, out _));
}
