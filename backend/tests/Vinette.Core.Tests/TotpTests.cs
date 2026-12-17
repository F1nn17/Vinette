using Vinette.Core.TwoFactor;

namespace Vinette.Core.Tests;

/// <summary>One-time codes by time (RFC 6238) and the recovery codes (VIN-213).</summary>
public sealed class TotpTests
{
    // The test secret of RFC 6238, appendix B ("12345678901234567890" in ASCII).
    private static readonly byte[] Rfc = System.Text.Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void The_Codes_Are_The_Ones_Of_The_Reference_Implementation(long seconds, string expected) =>
        Assert.Equal(expected, Totp.Compute(Rfc, Totp.StepOf(DateTimeOffset.FromUnixTimeSeconds(seconds))));

    [Fact]
    public void A_Code_Of_The_Neighbouring_Periods_Passes_But_Not_A_Farther_One()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var step = Totp.StepOf(now);

        Assert.True(Totp.Verify(Rfc, Totp.Compute(Rfc, step), now, 0, out var matched));
        Assert.Equal(step, matched);
        Assert.True(Totp.Verify(Rfc, Totp.Compute(Rfc, step - 1), now, 0, out _));
        Assert.True(Totp.Verify(Rfc, Totp.Compute(Rfc, step + 1), now, 0, out _));
        Assert.False(Totp.Verify(Rfc, Totp.Compute(Rfc, step + 3), now, 0, out _));
        Assert.False(Totp.Verify(Rfc, Totp.Compute(Rfc, step - 3), now, 0, out _));
    }

    [Fact]
    public void A_Code_That_Has_Passed_Once_Does_Not_Pass_Again()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var code = Totp.Compute(Rfc, Totp.StepOf(now));

        Assert.True(Totp.Verify(Rfc, code, now, 0, out var step));
        Assert.False(Totp.Verify(Rfc, code, now, step, out _));
        Assert.False(Totp.Verify(Rfc, Totp.Compute(Rfc, step - 1), now, step, out _)); // nor an older one
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    public void What_Is_Not_Six_Digits_Is_No_Code(string? typed)
    {
        Assert.Null(Totp.Normalize(typed));
        Assert.False(Totp.Verify(Rfc, typed, DateTimeOffset.UnixEpoch, 0, out _));
    }

    [Fact]
    public void Spaces_And_Dashes_Between_The_Groups_Are_Ignored() => Assert.Equal("287082", Totp.Normalize(" 287 082 "));

    [Fact]
    public void The_Secret_Is_Written_In_Base32_And_The_Address_Has_What_An_App_Needs()
    {
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.ToBase32(Rfc));
        var uri = Totp.ProvisioningUri("My Mail", "a@b.test", Rfc);
        Assert.StartsWith("otpauth://totp/My%20Mail:a%40b.test?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=My%20Mail&", uri, StringComparison.Ordinal);
        Assert.Contains("digits=6&period=30", uri, StringComparison.Ordinal);
    }

    [Fact]
    public void Recovery_Codes_Are_Ten_Different_Ones_That_Normalize_To_Themselves()
    {
        var codes = RecoveryCodes.Generate();

        Assert.Equal(RecoveryCodes.Count, codes.Count);
        Assert.Equal(codes.Count, codes.Distinct().Count());
        foreach (var code in codes)
        {
            Assert.Matches("^[A-Z2-9]{5}-[A-Z2-9]{5}$", code);
            Assert.Equal(code.Replace("-", string.Empty, StringComparison.Ordinal), RecoveryCodes.Normalize(code));
        }
    }

    [Fact]
    public void A_Recovery_Code_Is_Read_Without_Regard_To_Case_Dashes_And_Spaces()
    {
        Assert.Equal("K7QF29XMPD", RecoveryCodes.Normalize("k7qf2-9xmpd"));
        Assert.Equal("K7QF29XMPD", RecoveryCodes.Normalize(" K7QF2 9XMPD "));
        Assert.Null(RecoveryCodes.Normalize("K7QF2-9XMP")); // short
        Assert.Null(RecoveryCodes.Normalize("K7QF2-9XMP0")); // 0 is not in the alphabet
        Assert.Null(RecoveryCodes.Normalize(null));
    }
}
