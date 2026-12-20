using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vinette.Api.Push;

/// <summary>
/// Web Push without a library (VIN-250): the encryption of a message for a browser (RFC 8291, content coding <c>aes128gcm</c> of RFC 8188, ECDH on P-256) and
/// the proof that the sender is the server of this installation (VAPID, RFC 8292, a JWT signed with ES256). Only <c>System.Security.Cryptography</c> is used.
/// </summary>
public static class WebPushCrypto
{
    /// <summary>The size of a record of the content coding; a push message here is a few bytes, so there is always one record.</summary>
    internal const int RecordSize = 4096;

    private const int PublicKeyLength = 65;

    /// <summary>Encodes bytes as base64url without padding (the form the Push API and VAPID use).</summary>
    public static string Base64Url(ReadOnlySpan<byte> data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads base64url (with or without padding); null if it is not base64url.</summary>
    public static byte[]? FromBase64Url(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 4096)
        {
            return null;
        }

        var padded = text.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        try
        {
            return Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="point"/> is an uncompressed point of P-256 that lies on the curve (what a browser gives as <c>p256dh</c>).</summary>
    public static bool IsValidPublicKey(byte[]? point)
    {
        if (point is not { Length: PublicKeyLength } || point[0] != 0x04)
        {
            return false;
        }

        // On the curve y^2 = x^3 - 3x + b (mod p): a point that is not would give the sender a weak or no shared secret.
        var x = new BigInteger(point.AsSpan(1, 32), isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(point.AsSpan(33, 32), isUnsigned: true, isBigEndian: true);
        if (x >= P || y >= P)
        {
            return false;
        }

        var left = y * y % P;
        var right = (((x * x % P * x) - (3 * x) + B) % P + P) % P;
        if (left != right)
        {
            return false;
        }

        try
        {
            using var key = ImportPublic(point);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static readonly BigInteger P = BigInteger.Parse("0FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    private static readonly BigInteger B = BigInteger.Parse("05AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B", System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The body of a push message for the browser that owns <paramref name="userAgentPublicKey"/> and <paramref name="authSecret"/> (RFC 8291 section 3.4): the
    /// header of RFC 8188 (salt, record size, the sender's public key) and one encrypted record.
    /// </summary>
    public static byte[] Encrypt(byte[] plaintext, byte[] userAgentPublicKey, byte[] authSecret)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(plaintext, userAgentPublicKey, authSecret, ephemeral, RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>The same with the sender's key and the salt given (the test vector of RFC 8291 appendix A needs them).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5390:Do not hard-code encryption key", Justification = "The content key is derived with HKDF from the ECDH secret, the auth secret and the salt (RFC 8291); nothing is hard-coded.")]
    internal static byte[] Encrypt(byte[] plaintext, byte[] userAgentPublicKey, byte[] authSecret, ECDiffieHellman applicationServerKey, byte[] salt)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(applicationServerKey);
        if (authSecret is not { Length: 16 } || salt is not { Length: 16 } || !IsValidPublicKey(userAgentPublicKey))
        {
            throw new ArgumentException("The subscription keys are not valid.");
        }

        if (plaintext.Length > RecordSize - 17 - 1)
        {
            throw new ArgumentException("The message is too long for one record.", nameof(plaintext));
        }

        var asPublic = ExportPublic(applicationServerKey);
        using var userAgent = ImportPublic(userAgentPublicKey);
        var shared = applicationServerKey.DeriveRawSecretAgreement(userAgent.PublicKey);

        // IKM = HKDF(auth_secret, ecdh_secret, "WebPush: info" 0x00 ua_public as_public, 32)
        var keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), userAgentPublicKey, asPublic);
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);

        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var contentKey = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        // One record, the last one: the data, then the delimiter 0x02.
        var padded = new byte[plaintext.Length + 1];
        plaintext.CopyTo(padded, 0);
        padded[^1] = 0x02;
        var encrypted = new byte[padded.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(contentKey, 16))
        {
            aes.Encrypt(nonce, padded, encrypted, tag);
        }

        var header = new byte[16 + 4 + 1 + PublicKeyLength];
        salt.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16, 4), RecordSize);
        header[20] = PublicKeyLength;
        asPublic.CopyTo(header, 21);
        return Concat(header, encrypted, tag);
    }

    /// <summary>
    /// The <c>Authorization</c> header of a VAPID request to <paramref name="endpoint"/> (RFC 8292): <c>vapid t=&lt;jwt&gt;, k=&lt;public key&gt;</c>. The token names the origin of the push
    /// service, the time it ends (at most 24 hours) and the contact of the administrator.
    /// </summary>
    public static string VapidAuthorization(Uri endpoint, string subject, byte[] privateKey, byte[] publicKey, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var header = Base64Url(Encoding.UTF8.GetBytes("""{"typ":"JWT","alg":"ES256"}"""));
        var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["aud"] = endpoint.GetLeftPart(UriPartial.Authority),
            ["exp"] = now.AddHours(12).ToUnixTimeSeconds(),
            ["sub"] = subject,
        }));
        var signingInput = Encoding.ASCII.GetBytes(header + "." + claims);
        using var key = ImportSigningKey(privateKey, publicKey);
        var signature = key.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"vapid t={header}.{claims}.{Base64Url(signature)}, k={Base64Url(publicKey)}";
    }

    /// <summary>Whether the private and the public VAPID key belong together (a configuration mistake is found at the start, not at the first push).</summary>
    public static bool KeysMatch(byte[] privateKey, byte[] publicKey)
    {
        try
        {
            if (privateKey is not { Length: 32 } || !IsValidPublicKey(publicKey))
            {
                return false;
            }

            using var key = ImportSigningKey(privateKey, publicKey);
            var probe = "vinette"u8.ToArray();
            using var check = ECDsa.Create();
            check.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..65] } });
            return check.VerifyData(probe, key.SignData(probe, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static ECDsa ImportSigningKey(byte[] privateKey, byte[] publicKey)
    {
        var key = ECDsa.Create();
        key.ImportParameters(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = privateKey,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..65] },
        });
        return key;
    }

    private static ECDiffieHellman ImportPublic(byte[] point)
    {
        var key = ECDiffieHellman.Create();
        key.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point[1..33], Y = point[33..65] } });
        return key;
    }

    private static byte[] ExportPublic(ECDiffieHellman key)
    {
        var parameters = key.ExportParameters(includePrivateParameters: false);
        return Concat([0x04], parameters.Q.X!, parameters.Q.Y!);
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, at);
            at += part.Length;
        }

        return result;
    }
}
