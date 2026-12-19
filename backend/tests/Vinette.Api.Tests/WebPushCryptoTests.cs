using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vinette.Api.Configuration;
using Vinette.Api.Push;

namespace Vinette.Api.Tests;

/// <summary>Web Push without a library (VIN-250): the encryption against the test vector of RFC 8291 appendix A, the VAPID token, the keys and the endpoint rules.</summary>
public sealed class WebPushCryptoTests
{
    private static byte[] B(string base64Url) => WebPushCrypto.FromBase64Url(base64Url)!;

    private static ECDiffieHellman PrivateKey(byte[] d, byte[] point)
    {
        var key = ECDiffieHellman.Create();
        key.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
        return key;
    }

    // RFC 8291 appendix A
    private const string AsPrivate = "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw";
    private const string AsPublic = "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
    private const string UaPrivate = "q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94";
    private const string UaPublic = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
    private const string AuthSecret = "BTBZMqHH6r4Tts7J_aSIgg";
    private const string Salt = "DGv6ra1nlYgDCS1FRnbzlw";
    private const string Expected = "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

    [Fact]
    public void The_Message_Of_The_Test_Vector_Of_RFC_8291_Is_Made_Exactly()
    {
        using var server = PrivateKey(B(AsPrivate), B(AsPublic));

        var body = WebPushCrypto.Encrypt(Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon"), B(UaPublic), B(AuthSecret), server, B(Salt));

        Assert.Equal(Expected, WebPushCrypto.Base64Url(body));
    }

    /// <summary>What the browser does: the other end of the same agreement.</summary>
    private static byte[] Decrypt(byte[] body, ECDiffieHellman userAgent, byte[] userAgentPublic, byte[] authSecret)
    {
        var salt = body[..16];
        var idLength = body[20];
        var asPublic = body[21..(21 + idLength)];
        var cipher = body[(21 + idLength)..];
        using var sender = ECDiffieHellman.Create();
        sender.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] } });
        var shared = userAgent.DeriveRawSecretAgreement(sender.PublicKey);
        var info = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), userAgentPublic, asPublic);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret), 32, info);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var key = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
        var plain = new byte[cipher.Length - 16];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher[..^16], cipher[^16..], plain);
        return plain;
    }

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    [Fact]
    public void A_Message_Made_With_Fresh_Keys_Is_Read_By_The_Browser_And_Carries_No_Padding_Surprises()
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        var point = Concat([0x04], p.Q.X!, p.Q.Y!);
        var secret = RandomNumberGenerator.GetBytes(16);

        var body = WebPushCrypto.Encrypt("""{"t":"mail"}"""u8.ToArray(), point, secret);
        var plain = Decrypt(body, browser, point, secret);

        Assert.Equal(0x02, plain[^1]);
        Assert.Equal("""{"t":"mail"}""", Encoding.UTF8.GetString(plain[..^1]));
        // a second message is not the same bytes (new salt, new key)
        Assert.NotEqual(body, WebPushCrypto.Encrypt("""{"t":"mail"}"""u8.ToArray(), point, secret));
    }

    [Fact]
    public void Keys_That_Are_Not_Usable_Are_Refused()
    {
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt([1], B(UaPublic), new byte[15]));
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt([1], new byte[65], new byte[16]));
        Assert.False(WebPushCrypto.IsValidPublicKey(null));
        Assert.False(WebPushCrypto.IsValidPublicKey(B(UaPrivate)));
        var offCurve = (byte[])B(UaPublic).Clone();
        offCurve[40] ^= 0xFF;
        Assert.False(WebPushCrypto.IsValidPublicKey(offCurve));
        Assert.True(WebPushCrypto.IsValidPublicKey(B(UaPublic)));
    }

    public static (string Private, string Public) NewVapidKeys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(true);
        return (WebPushCrypto.Base64Url(p.D!), WebPushCrypto.Base64Url(Concat([0x04], p.Q.X!, p.Q.Y!)));
    }

    [Fact]
    public void The_VAPID_Token_Names_The_Push_Service_The_Contact_And_An_End_And_Is_Signed_By_The_Key()
    {
        var (priv, pub) = NewVapidKeys();
        var now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        var header = WebPushCrypto.VapidAuthorization(new Uri("https://push.example.net:443/send/abc"), "mailto:admin@example.org", B(priv), B(pub), now);

        Assert.StartsWith("vapid t=", header, StringComparison.Ordinal);
        var parts = header["vapid t=".Length..].Split(", k=");
        Assert.Equal(pub, parts[1]);
        var jwt = parts[0].Split('.');
        Assert.Equal("""{"typ":"JWT","alg":"ES256"}""", Encoding.UTF8.GetString(B(jwt[0])));
        var claims = JsonDocument.Parse(B(jwt[1])).RootElement;
        Assert.Equal("https://push.example.net", claims.GetProperty("aud").GetString());
        Assert.Equal("mailto:admin@example.org", claims.GetProperty("sub").GetString());
        Assert.Equal(now.AddHours(12).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
        Assert.True(claims.GetProperty("exp").GetInt64() - now.ToUnixTimeSeconds() <= 24 * 3600);
        using var verify = ECDsa.Create();
        var point = B(pub);
        verify.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
        Assert.True(verify.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), B(jwt[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void A_Key_Pair_Is_Checked_For_Belonging_Together()
    {
        var (priv, pub) = NewVapidKeys();
        var (otherPriv, _) = NewVapidKeys();

        Assert.True(WebPushCrypto.KeysMatch(B(priv), B(pub)));
        Assert.False(WebPushCrypto.KeysMatch(B(otherPriv), B(pub)));
        Assert.False(WebPushCrypto.KeysMatch([1, 2, 3], B(pub)));
    }

    [Fact]
    public void The_Options_Are_Checked_At_The_Start_Only_When_Push_Is_On()
    {
        Assert.Empty(Validate(new PushOptions()));
        var (priv, pub) = NewVapidKeys();
        var good = new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "mailto:admin@example.org" };
        Assert.Empty(Validate(good));

        Assert.NotEmpty(Validate(new PushOptions { Enabled = true, Subject = "mailto:admin@example.org" }));
        Assert.NotEmpty(Validate(new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "admin@example.org" }));
        Assert.NotEmpty(Validate(new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "http://example.org" }));
        Assert.Empty(Validate(new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "https://example.org/contact" }));
    }

    private static List<System.ComponentModel.DataAnnotations.ValidationResult> Validate(PushOptions options) => [.. options.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(options))];

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/abc", true)]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData("https://[::1]/x", false)]
    [InlineData("https://localhost/x", false)]
    [InlineData("https://intranet/x", false)]
    [InlineData("https://user:pw@fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false)]
    [InlineData("https://fcm.googleapis.com/x#frag", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void An_Endpoint_Must_Be_A_Named_Https_Service(string? endpoint, bool allowed) =>
        Assert.Equal(allowed, PushEndpointPolicy.IsAllowed(endpoint, out _));
}
