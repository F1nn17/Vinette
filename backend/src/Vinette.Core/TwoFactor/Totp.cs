using System.Security.Cryptography;
using System.Text;

namespace Vinette.Core.TwoFactor;

/// <summary>
/// One-time codes by time (TOTP, RFC 6238 over HOTP, RFC 4226): six digits, a new code every thirty seconds, HMAC-SHA1, as every authenticator app expects.
/// </summary>
public static class Totp
{
    /// <summary>How many bytes the secret has (160 bits, the length RFC 4226 recommends).</summary>
    public const int SecretLength = 20;

    /// <summary>How many digits a code has.</summary>
    public const int Digits = 6;

    /// <summary>How long a code is the current one.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    /// <summary>How many periods before and after the current one still pass: a clock that is a little off, a code typed slowly.</summary>
    public const int Window = 1;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretLength);

    /// <summary>The number of the period that <paramref name="moment"/> falls into.</summary>
    public static long StepOf(DateTimeOffset moment) => moment.ToUnixTimeSeconds() / (long)Period.TotalSeconds;

    /// <summary>The code of one period.</summary>
    public static string Compute(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
#pragma warning disable CA5350 // RFC 4226 defines HOTP over HMAC-SHA1; authenticator apps all use it, and HMAC does not suffer from the weakness of the bare hash.
        _ = HMACSHA1.HashData(secret, counter, hash);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Whether <paramref name="code"/> is right for a period near <paramref name="now"/>. A code is good once: only a period after <paramref name="lastUsedStep"/>
    /// passes, so a code that was seen (over a shoulder, in a log of a proxy) is of no use a second time.
    /// </summary>
    /// <param name="matchedStep">The period the code belonged to; keep it as the new <paramref name="lastUsedStep"/>.</param>
    public static bool Verify(ReadOnlySpan<byte> secret, string? code, DateTimeOffset now, long lastUsedStep, out long matchedStep)
    {
        matchedStep = 0;
        var typed = Normalize(code);
        if (typed is null)
        {
            return false;
        }

        var typedBytes = Encoding.ASCII.GetBytes(typed);
        var current = StepOf(now);
        var found = false;
        // Every period of the window is looked at, whatever the first answer was, so that the time taken does not tell which one matched.
        for (var step = current - Window; step <= current + Window; step++)
        {
            var good = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Compute(secret, step)), typedBytes);
            if (good && step > lastUsedStep && !found)
            {
                found = true;
                matchedStep = step;
            }
        }

        return found;
    }

    /// <summary>The code as digits only (spaces and dashes a person types between groups are dropped); null when it cannot be a code.</summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 16)
        {
            return null;
        }

        var digits = new StringBuilder(Digits);
        foreach (var c in code)
        {
            if (c is ' ' or '-')
            {
                continue;
            }

            if (c is < '0' or > '9')
            {
                return null;
            }

            digits.Append(c);
        }

        return digits.Length == Digits ? digits.ToString() : null;
    }

    /// <summary>The secret as the letters and digits an authenticator app takes (Base32, RFC 4648, no padding).</summary>
    public static string ToBase32(ReadOnlySpan<byte> data)
    {
        var result = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                result.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            result.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return result.ToString();
    }

    /// <summary>The address an authenticator app opens to add the account (<c>otpauth://</c>, the format of the Google Authenticator key URI).</summary>
    public static string ProvisioningUri(string issuer, string account, ReadOnlySpan<byte> secret)
    {
        var label = Uri.EscapeDataString(issuer) + ":" + Uri.EscapeDataString(account);
        return $"otpauth://totp/{label}?secret={ToBase32(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={(int)Period.TotalSeconds}";
    }
}
