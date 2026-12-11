using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// Robustness against damaged input, with no tool beyond the test framework (VIN-170): the known mails and the known attack strings are damaged
/// at random (a byte flipped, a piece cut out, doubled, an attack word put in the middle, cut short) and fed to the parser and the sanitizer. The
/// seed is fixed, so a failure can be repeated exactly: the message names the case and the iteration. It does not replace a coverage-guided fuzzer, but it
/// finds the cases where one odd byte makes the parser throw, hang, or the cleaner let something through.
/// </summary>
public partial class XssVectorTests
{
    private const int RoundsPerInput = 60;

    private static readonly string[] Dictionary =
    [
        "<script>", "</script>", "<img src=x onerror=alert(1)>", "javascript:", "\" onmouseover=\"", "<svg onload=", "<iframe src=", "<style>@import", "url(http://x/",
        "<!--", "-->", "<![CDATA[", "&#x6a;avascript:", "\0", "\r\n--", "Content-Type: multipart/mixed; boundary=", "=?utf-8?B?", "=?koi8-r?Q?", "﻿", "‮",
    ];

    /// <summary>One damage to the text; which one and where is drawn from <paramref name="random"/>.</summary>
    private static string Damage(string text, Random random)
    {
        if (text.Length == 0)
        {
            return Dictionary[random.Next(Dictionary.Length)];
        }

        var at = random.Next(text.Length);
        var length = random.Next(1, Math.Min(40, text.Length - at) + 1);
        return random.Next(6) switch
        {
            0 => text[..at] + (char)random.Next(0, 0x250) + text[(at + 1)..], // another character in place of one
            1 => text.Remove(at, length), // a piece cut out
            2 => text.Insert(at, text.Substring(at, length)), // a piece doubled
            3 => text.Insert(at, Dictionary[random.Next(Dictionary.Length)]), // an attack word in the middle
            4 => text[..at], // cut short
            _ => text.Insert(at, new string(text[at], random.Next(2, 500))), // a character repeated
        };
    }

    private static string Mutate(string text, Random random)
    {
        var rounds = random.Next(1, 4);
        for (var i = 0; i < rounds; i++)
        {
            text = Damage(text, random);
        }

        return text;
    }

    [Fact]
    public void Damaged_Attack_Strings_Are_Still_Cleaned_To_Inert_Output()
    {
        var random = new Random(20261211);
        var cases = 0;
        foreach (var vector in Load().Vectors)
        {
            for (var round = 0; round < RoundsPerInput; round++)
            {
                var html = Mutate(vector.Html, random);
                SanitizedHtml result;
                try
                {
                    result = Sanitizer.Sanitize(html);
                }
                catch (Exception exception)
                {
                    Assert.Fail($"{vector.Id} round {round}: the sanitizer threw {exception.GetType().Name} for {Show(html)}");
                    return;
                }

                var problems = Violations(result.Html);
                Assert.True(problems.Count == 0, $"{vector.Id} round {round}: {string.Join("; ", problems)} in the output for {Show(html)}");
                cases++;
            }
        }

        Assert.True(cases >= 1000, $"only {cases} damaged cases ran");
    }

    [Fact]
    public async Task Damaged_Mails_Never_Make_The_Parser_Throw_Or_Run_Away()
    {
        var random = new Random(20261212);
        var parser = new MimeMessageParser();
        var files = Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "fixtures"), "*.eml").Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(files);
        var cases = 0;
        foreach (var file in files)
        {
            var original = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
            for (var round = 0; round < RoundsPerInput; round++)
            {
                var mail = Mutate(original, random);
                using var source = new MemoryStream(Encoding.Latin1.GetBytes(mail));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    var parsed = await parser.ParseAsync(source, timeout.Token);
                    // The HTML of a damaged mail goes through the same cleaner on its way to the reader: it must be inert too.
                    if (parsed.Html is { Length: > 0 } body)
                    {
                        Assert.Empty(Violations(Sanitizer.Sanitize(body).Html));
                    }
                }
                catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
                {
                    Assert.Fail($"{Path.GetFileName(file)} round {round}: parsing took longer than 20 seconds for {Show(mail)}");
                }
                catch (Exception exception) when (exception is not Xunit.Sdk.XunitException)
                {
                    Assert.Fail($"{Path.GetFileName(file)} round {round}: the parser threw {exception.GetType().Name} for {Show(mail)}");
                }

                cases++;
            }
        }

        Assert.True(cases >= files.Count * RoundsPerInput);
    }

    private static string Show(string input) => input.Length <= 240 ? input.ReplaceLineEndings("\\n") : input[..240].ReplaceLineEndings("\\n") + "... (" + input.Length + " characters)";
}
