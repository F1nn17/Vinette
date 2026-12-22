using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vinette.Core.TwoFactor;

/// <summary>
/// What is kept of a recovery code (VIN-309, ASVS 5.0 6.5.2, ADR-0025): not the code, not an encryption of it, but a salted slow hash, <c>pbkdf2-sha512$iterations$salt$hash</c>
/// (Base64 for the last two). A code has about 50 bits, so a fast hash would be undone by guessing; the cost per guess is what keeps a stolen document useless.
/// </summary>
/// <remarks>
/// PBKDF2-HMAC-SHA512 with 210 000 iterations is the figure of the OWASP Password Storage Cheat Sheet for this function; it is built into .NET (no package). The iteration count is written into every
/// hash, so a later version can raise it and still check the old ones. Each hash has its own random salt; two equal codes never give two equal values. The comparison takes the same time wherever
/// the hashes differ.
/// </remarks>
public sealed class RecoveryCodeHasher
{
    /// <summary>The cost of a new hash (OWASP, PBKDF2-HMAC-SHA512).</summary>
    public const int DefaultIterations = 210_000;

    /// <summary>The most iterations a stored hash may ask for: a document that was altered must not turn a sign-in into minutes of work.</summary>
    public const int MaxIterations = 2_000_000;

    private const string Scheme = "pbkdf2-sha512";
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private readonly int iterations;

    public RecoveryCodeHasher()
        : this(DefaultIterations)
    {
    }

    /// <param name="iterations">The cost of new hashes (only tests use a smaller number than <see cref="DefaultIterations"/>).</param>
    public RecoveryCodeHasher(int iterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, MaxIterations);
        this.iterations = iterations;
    }

    /// <summary>The hash of a code in the form <see cref="RecoveryCodes.Normalize"/> gives, with a new salt.</summary>
    public string Hash(string normalizedCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(normalizedCode);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(normalizedCode, salt, iterations);
        return string.Create(CultureInfo.InvariantCulture, $"{Scheme}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    /// <summary>Whether <paramref name="stored"/> is the hash of <paramref name="normalizedCode"/>. A value that is not a hash of this kind (damaged, altered) matches nothing; it never throws.</summary>
    public static bool Matches(string normalizedCode, string stored)
    {
        if (!TryParse(stored, out var cost, out var salt, out var expected))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Derive(normalizedCode, salt, cost), expected);
    }

    /// <summary>Whether <paramref name="stored"/> looks like a hash this class wrote (the shape only, no work).</summary>
    public static bool IsHash(string? stored) => stored is not null && TryParse(stored, out _, out _, out _);

    private static byte[] Derive(string normalizedCode, byte[] salt, int cost) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(normalizedCode), salt, cost, HashAlgorithmName.SHA512, HashBytes);

    private static bool TryParse(string stored, out int cost, out byte[] salt, out byte[] hash)
    {
        cost = 0;
        salt = [];
        hash = [];
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme)
        {
            return false;
        }

        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out cost) || cost < 1 || cost > MaxIterations)
        {
            return false;
        }

        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length == SaltBytes && hash.Length == HashBytes;
    }
}
