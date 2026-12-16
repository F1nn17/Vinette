using System.Diagnostics;
using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// A mutation fuzzer for the part of the application that reads mail from strangers: every fixture is damaged in thousands of ways (bytes flipped, ranges
/// cut out, repeated or swapped, cut short, boundaries and headers of the wrong kind inserted), and each result has to be read without an exception and in
/// a short time, then its HTML cleaned within the same limits. The seeds are fixed, so a failure names the case and can be replayed.
/// </summary>
public class MimeParserFuzzTests
{
    private const int MutationsPerFixture = 150;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private static readonly MimeMessageParser Parser = new();
    private static readonly MessageHtmlSanitizer Sanitizer = new();

    private static readonly string[] Snippets =
    [
        "\r\n--", "\r\n--boundary", "--\r\n", "\r\nContent-Type: multipart/mixed; boundary=\"", "\r\nContent-Type: message/rfc822\r\n\r\n",
        "\r\nContent-Transfer-Encoding: base64\r\n", "\r\nContent-Transfer-Encoding: quoted-printable\r\n", "=?utf-8?B?", "=?koi8-r?Q?", "?=",
        "\r\nContent-Disposition: attachment; filename=\"", "\r\nContent-ID: <", "\r\nContent-Type: text/html; charset=\"", "\0", "\r\n\r\n", "\n\n",
        "=\r\n", "=ZZ", "\r\nFrom: ", "\r\nContent-Type: multipart/alternative; boundary=", "\r\nContent-Type: text/html\r\n\r\n<div>", "\r\n \r\n ",
    ];

    public static IEnumerable<string> FixtureNames() =>
        Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "fixtures"), "*.eml").Select(Path.GetFileName).Order(StringComparer.Ordinal)!;

    public static TheoryData<string> Fixtures() => [.. FixtureNames()];

    private static byte[] Mutate(byte[] original, Random random)
    {
        var data = original.ToList();
        for (var round = random.Next(1, 4); round > 0 && data.Count > 0; round--)
        {
            var at = random.Next(data.Count);
            switch (random.Next(7))
            {
                case 0: // flip bytes
                    for (var i = 0; i < random.Next(1, 20); i++)
                    {
                        data[random.Next(data.Count)] = (byte)random.Next(256);
                    }

                    break;
                case 1: // cut a range out
                    data.RemoveRange(at, Math.Min(random.Next(1, 400), data.Count - at));
                    break;
                case 2: // repeat a range
                    var length = Math.Min(random.Next(1, 300), data.Count - at);
                    data.InsertRange(at, data.GetRange(at, length).ToArray());
                    break;
                case 3: // cut short
                    data.RemoveRange(at, data.Count - at);
                    break;
                case 4: // something of the format, in the wrong place
                    data.InsertRange(at, Encoding.Latin1.GetBytes(Snippets[random.Next(Snippets.Length)]));
                    break;
                case 5: // swap two ranges
                    var other = random.Next(data.Count);
                    var size = Math.Min(Math.Min(random.Next(1, 200), data.Count - at), data.Count - other);
                    for (var i = 0; i < size; i++)
                    {
                        (data[at + i], data[other + i]) = (data[other + i], data[at + i]);
                    }

                    break;
                default: // line endings
                    for (var i = 0; i < data.Count - 1; i++)
                    {
                        if (data[i] == '\r' && data[i + 1] == '\n' && random.Next(3) == 0)
                        {
                            data.RemoveAt(i);
                        }
                    }

                    break;
            }
        }

        return [.. data];
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task A_Damaged_Fixture_Is_Read_Without_An_Exception_And_Its_Html_Is_Cleaned_In_Time(string fixture)
    {
        var original = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", fixture), TestContext.Current.CancellationToken);
        var random = new Random(fixture.Aggregate(0x5EED, (hash, c) => (hash * 31) + c));
        for (var n = 0; n < MutationsPerFixture; n++)
        {
            var bytes = Mutate(original, random);
            var watch = Stopwatch.StartNew();
            try
            {
                await using var stream = new MemoryStream(bytes, writable: false);
                var parsed = await Parser.ParseAsync(stream, TestContext.Current.CancellationToken);
                var cleaned = Sanitizer.Sanitize(parsed.Html, null, MessageLimits.DefaultBodyChars);
                Assert.DoesNotContain("<script", cleaned.Html, StringComparison.OrdinalIgnoreCase);
                foreach (var attachment in parsed.Attachments.Take(3))
                {
                    await using var again = new MemoryStream(bytes, writable: false);
                    _ = await Parser.ExtractAttachmentAsync(again, attachment.PartId, TestContext.Current.CancellationToken);
                }
            }
            catch (Exception exception) when (exception is not Xunit.Sdk.XunitException)
            {
                Assert.Fail($"{fixture} mutation {n}: {exception.GetType().Name}: {exception.Message}");
            }

            Assert.True(watch.Elapsed < Limit, $"{fixture} mutation {n}: took {watch.Elapsed} for {bytes.Length} bytes");
        }
    }

    [Fact]
    public async Task Parts_Nested_Far_Deeper_Than_The_Limit_Are_Read_In_Time_Without_An_Exception()
    {
        var text = new StringBuilder("From: a@example.org\r\nSubject: deep\r\nMIME-Version: 1.0\r\n");
        for (var i = 0; i < 400; i++)
        {
            text.Append("Content-Type: multipart/mixed; boundary=\"b").Append(i).Append("\"\r\n\r\n--b").Append(i).Append("\r\n");
        }

        text.Append("Content-Type: text/html\r\n\r\n<p>x</p>\r\n");
        var watch = Stopwatch.StartNew();

        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text.ToString()));
        _ = await Parser.ParseAsync(stream, TestContext.Current.CancellationToken);

        Assert.True(watch.Elapsed < Limit, $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Thousands_Of_Small_Parts_Are_Read_In_Time_Without_An_Exception()
    {
        var text = new StringBuilder("From: a@example.org\r\nSubject: many\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"b\"\r\n\r\n");
        for (var i = 0; i < 20_000; i++)
        {
            text.Append("--b\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=\"f").Append(i).Append(".txt\"\r\n\r\nx\r\n");
        }

        text.Append("--b--\r\n");
        var watch = Stopwatch.StartNew();

        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(text.ToString()));
        var parsed = await Parser.ParseAsync(stream, TestContext.Current.CancellationToken);

        Assert.True(parsed.Attachments.Count <= MimeMessageParser.MaxParts);
        Assert.True(watch.Elapsed < Limit, $"took {watch.Elapsed}");
    }
}
