using System.Security.Cryptography;
using System.Text;

namespace Vinette.Core.TwoFactor;

/// <summary>
/// Codes that open the mailbox when the second factor is lost (a phone in a river). Each is ten letters and digits in two groups (<c>K7QF2-9XMPD</c>); each works once.
/// </summary>
public static class RecoveryCodes
{
    /// <summary>How many codes a set has.</summary>
    public const int Count = 10;

    // No 0/O and 1/I/L: a code is read off paper.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int GroupLength = 5;

    public static IReadOnlyList<string> Generate()
    {
        var codes = new List<string>(Count);
        for (var i = 0; i < Count; i++)
        {
            var letters = new char[GroupLength * 2];
            for (var j = 0; j < letters.Length; j++)
            {
                letters[j] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }

            codes.Add(new string(letters, 0, GroupLength) + "-" + new string(letters, GroupLength, GroupLength));
        }

        return codes;
    }

    /// <summary>The code in the form it is kept and compared in: upper case, no dash or space. Null when it cannot be a code.</summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 24)
        {
            return null;
        }

        var result = new StringBuilder(GroupLength * 2);
        foreach (var c in code)
        {
            if (c is ' ' or '-')
            {
                continue;
            }

            var upper = char.ToUpperInvariant(c);
            if (Alphabet.IndexOf(upper, StringComparison.Ordinal) < 0)
            {
                return null;
            }

            result.Append(upper);
        }

        return result.Length == GroupLength * 2 ? result.ToString() : null;
    }

    /// <summary>Whether two codes are the same, in time that does not depend on where they differ.</summary>
    public static bool Same(string normalizedA, string normalizedB) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(normalizedA), Encoding.ASCII.GetBytes(normalizedB));
}
