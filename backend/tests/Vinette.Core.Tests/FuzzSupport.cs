using System.Diagnostics;

namespace Vinette.Core.Tests;

/// <summary>
/// What the fuzz and property tests share. The seeds are fixed, so a failure names the case (seed and round) and can be replayed. The tests of one
/// class run a few hundred rounds in <c>make test</c>; the same rounds with a count of tens of thousands carry the trait <c>Category=Long</c>
/// (<c>make test-long</c>, nightly in CI).
/// </summary>
internal static class FuzzSupport
{
    /// <summary>Rounds of a test that runs with every <c>make test</c>.</summary>
    public const int Quick = 300;

    /// <summary>Rounds of a test of the long category.</summary>
    public const int Long = 40_000;

    /// <summary>
    /// Set by the mutation run (<c>mutation.yml</c>): Stryker repeats the tests for thousands of changed copies of the code, and the long rounds alone take
    /// twenty times as long as all other tests. Their quick twins, with the same seeds, stay in.
    /// </summary>
    public static bool MutationRun => Environment.GetEnvironmentVariable("VINETTE_MUTATION_RUN") == "1";

    public const string LongSkipped = "The long rounds are left out of the mutation run.";

    /// <summary>The longest time one input may take to read, even on a slow runner.</summary>
    public static readonly TimeSpan PerInput = TimeSpan.FromSeconds(5);

    /// <summary>Damages the text: characters flipped, ranges cut out or repeated, pieces of the format inserted.</summary>
    public static string Mutate(string original, Random random, string[] snippets)
    {
        var text = new System.Text.StringBuilder(original);
        for (var round = random.Next(1, 5); round > 0; round--)
        {
            if (text.Length == 0)
            {
                text.Append(snippets[random.Next(snippets.Length)]);
                continue;
            }

            var at = random.Next(text.Length);
            switch (random.Next(7))
            {
                case 0:
                    text[at] = (char)random.Next(0, 0x250);
                    break;
                case 1:
                    text.Remove(at, Math.Min(text.Length - at, random.Next(1, 40)));
                    break;
                case 2:
                    var piece = text.ToString(at, Math.Min(text.Length - at, random.Next(1, 80)));
                    text.Insert(at, piece);
                    break;
                case 3:
                    text.Insert(at, snippets[random.Next(snippets.Length)]);
                    break;
                case 4:
                    text.Length = at;
                    break;
                case 5:
                    text.Insert(at, new string(text[at], random.Next(1, 300)));
                    break;
                default:
                    var other = random.Next(text.Length);
                    (text[at], text[other]) = (text[other], text[at]);
                    break;
            }
        }

        return text.ToString();
    }

    /// <summary>Damages bytes the same way.</summary>
    public static byte[] Mutate(byte[] original, Random random, byte[][] snippets)
    {
        var data = original.ToList();
        for (var round = random.Next(1, 5); round > 0; round--)
        {
            if (data.Count == 0)
            {
                data.AddRange(snippets[random.Next(snippets.Length)]);
                continue;
            }

            var at = random.Next(data.Count);
            switch (random.Next(5))
            {
                case 0:
                    data[at] = (byte)random.Next(256);
                    break;
                case 1:
                    data.RemoveRange(at, Math.Min(data.Count - at, random.Next(1, 40)));
                    break;
                case 2:
                    data.InsertRange(at, snippets[random.Next(snippets.Length)]);
                    break;
                case 3:
                    data.RemoveRange(at, data.Count - at);
                    break;
                default:
                    data.InsertRange(at, data.GetRange(at, Math.Min(data.Count - at, random.Next(1, 80))));
                    break;
            }
        }

        return [.. data];
    }

    /// <summary>Runs the action and fails when it takes longer than <see cref="PerInput"/>.</summary>
    public static void Within(string what, Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        Assert.True(watch.Elapsed < PerInput, $"{what} took {watch.Elapsed.TotalSeconds:F1} s");
    }

    /// <summary>Random text of the kinds that break parsers: quotes, backslashes, semicolons, line ends, other scripts.</summary>
    public static string Text(Random random, int max, bool controls = false)
    {
        const string Alphabet = "abcXYZ019 .,:;@<>()\"'\\/%*?=+-_&#|{}[]\tЖёдлинный日本語";
        var length = random.Next(0, max + 1);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = controls && random.Next(12) == 0 ? (char)random.Next(0, 32) : Alphabet[random.Next(Alphabet.Length)];
        }

        return new string(chars);
    }
}
