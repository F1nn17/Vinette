using System.Text;
using Vinette.Core.Contacts;
using Vinette.Core.Filters;
using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

/// <summary>
/// Fuzz and property tests (VIN-283) of the other readers of text from strangers: mbox files, address cards, the unsubscribe header and the filter script.
/// Damaged input may be refused, never crash or hang; what the program writes it must read back.
/// </summary>
public sealed class ParsersFuzzTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    // ----- mbox -----

    private static readonly byte[][] MboxSnippets =
    [
        "\nFrom "u8.ToArray(), "\n\nFrom x Mon Jan 1 00:00:00 2026\n"u8.ToArray(), ">From "u8.ToArray(), ">>From "u8.ToArray(), "\r\n"u8.ToArray(), "\0"u8.ToArray(), "\nStatus: RO\n"u8.ToArray(),
        "From "u8.ToArray(), "\n\n\n\n"u8.ToArray(),
    ];

    private static byte[] MboxSeed(Random random)
    {
        using var output = new MemoryStream();
        for (var i = random.Next(1, 4); i > 0; i--)
        {
            var lines = Enumerable.Range(0, random.Next(1, 8)).Select(_ => random.Next(5) switch
            {
                0 => "From " + FuzzSupport.Text(random, 10),
                1 => ">From " + FuzzSupport.Text(random, 10),
                2 => string.Empty,
                _ => FuzzSupport.Text(random, 40),
            });
            var message = Encoding.UTF8.GetBytes("Subject: x\n\n" + string.Join('\n', lines) + "\nend\n");
            Mbox.WriteAsync(output, message, DateTimeOffset.UnixEpoch.AddDays(random.Next(20000)), random.Next(2) == 0, Token).GetAwaiter().GetResult();
        }

        return output.ToArray();
    }

    [Fact]
    public Task A_Damaged_Mbox_File_Is_Read_Or_Refused_Quick() => DamagedMbox(FuzzSupport.Quick);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public Task A_Damaged_Mbox_File_Is_Read_Or_Refused_Long() => DamagedMbox(FuzzSupport.Long);

    private static async Task DamagedMbox(int rounds)
    {
        var random = new Random(11);
        for (var round = 0; round < rounds; round++)
        {
            var data = FuzzSupport.Mutate(MboxSeed(random), random, MboxSnippets);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await foreach (var message in Mbox.ReadAsync(new MemoryStream(data), random.Next(2) == 0 ? 64 : 1 << 20, Token))
                {
                    Assert.NotNull(message.Content);
                }
            }
            catch (FormatException)
            {
                // "not an mbox file": the one refusal the reader has
            }

            Assert.True(watch.Elapsed < FuzzSupport.PerInput, $"round {round} took {watch.Elapsed.TotalSeconds:F1} s");
        }
    }

    [Fact]
    public async Task Mails_Written_To_Mbox_Are_Read_Back_The_Same()
    {
        var random = new Random(5);
        for (var round = 0; round < FuzzSupport.Quick; round++)
        {
            var sent = new List<byte[]>();
            using var file = new MemoryStream();
            for (var i = random.Next(1, 5); i > 0; i--)
            {
                var lines = Enumerable.Range(0, random.Next(1, 10)).Select(_ => random.Next(4) switch
                {
                    0 => "From " + FuzzSupport.Text(random, 12),
                    1 => ">From " + FuzzSupport.Text(random, 12),
                    2 => ">>From",
                    _ => FuzzSupport.Text(random, 30),
                });
                var message = Encoding.UTF8.GetBytes("Subject: s\n\n" + string.Join('\n', lines) + "\nlast line\n");
                sent.Add(message);
                await Mbox.WriteAsync(file, message, DateTimeOffset.UnixEpoch, false, Token);
            }

            file.Position = 0;
            var read = new List<MboxMessage>();
            await foreach (var m in Mbox.ReadAsync(file, 1 << 20, Token))
            {
                read.Add(m);
            }

            Assert.Equal(sent.Count, read.Count);
            for (var i = 0; i < sent.Count; i++)
            {
                Assert.Equal(Encoding.UTF8.GetString(sent[i]).TrimEnd('\n'), Encoding.UTF8.GetString(read[i].Content).TrimEnd('\n'));
            }
        }
    }

    // ----- cards -----

    private static readonly string[] CardSnippets =
    [
        "\r\nBEGIN:VCARD\r\n", "\r\nEND:VCARD\r\n", "\r\n ", "\r\n\t", "\\n", "\\;", "\\,", "\\", ";TYPE=", ";ENCODING=b", "\r\nitem1.EMAIL:", "\r\nPHOTO;ENCODING=b:", "\r\nN:;;;;", "\r\nFN:",
        "\r\nEMAIL;TYPE=\"", "\r\nORG:", "\r\nCATEGORIES:,,,", "\0", "\r\nVERSION:4.0\r\n",
    ];

    private const string Card =
        "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:abc-1\r\nFN:Анна Смирнова\r\nN:Смирнова;Анна;;;\r\nEMAIL;TYPE=INTERNET,WORK:anna@example.org\r\nitem1.EMAIL;TYPE=HOME:anna.home@example.org\r\n" +
        "TEL;TYPE=CELL;VALUE=uri:tel:+7 495 000\r\nORG:Ромашка\\, ООО;Отдел\r\nNOTE:Строка 1\\nСтрока 2\r\nCATEGORIES:Клиенты,Москва\r\nPHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQ\r\n AAAA\r\nEND:VCARD\r\n";

    [Fact]
    public void A_Damaged_Card_Is_Split_Read_And_Written_Back_Quick() => DamagedCards(FuzzSupport.Quick);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void A_Damaged_Card_Is_Split_Read_And_Written_Back_Long() => DamagedCards(FuzzSupport.Long);

    private static void DamagedCards(int rounds)
    {
        var random = new Random(31);
        for (var round = 0; round < rounds; round++)
        {
            var text = FuzzSupport.Mutate(Card + Card.Replace("abc-1", "abc-2", StringComparison.Ordinal), random, CardSnippets);
            FuzzSupport.Within($"round {round}", () =>
            {
                foreach (var card in VCardCodec.SplitCards(text).Take(50))
                {
                    _ = VCardCodec.EnsureUid(card, "uid-x");
                    if (VCardCodec.Parse("x.vcf", null, card) is { } contact)
                    {
                        _ = VCardCodec.Write(contact.Uid, new ContactInput(contact.Name, contact.Emails, contact.Phones, contact.Organization, contact.Note, contact.Groups), card);
                    }
                }
            });
        }
    }

    [Fact]
    public void A_Card_That_Is_Written_Is_Read_Back_Whatever_The_Text()
    {
        var random = new Random(9);
        for (var round = 0; round < FuzzSupport.Quick; round++)
        {
            string Clean() => FuzzSupport.Text(random, 40).Replace('\t', ' ').Trim();
            var name = "N" + Clean();
            var input = new ContactInput(name, [new ContactEmail("a" + random.Next(99) + "@example.org", "work")], [new ContactPhone("+" + random.Next(1_000_000, 9_999_999), null)], Clean(), Clean() + "\nsecond;line,x\\y", ["G" + Clean()]);

            var card = VCardCodec.Write("uid-" + round, input);
            var read = VCardCodec.Parse("c.vcf", null, card);

            Assert.NotNull(read);
            Assert.Equal("uid-" + round, read.Uid);
            Assert.Equal(input.Name, read.Name);
            Assert.Equal(input.Note.Replace("\n", "\n", StringComparison.Ordinal), read.Note);
            Assert.Equal(input.Organization, read.Organization);
            Assert.Equal(input.Emails[0].Value, read.Emails[0].Value);
        }
    }

    // ----- the unsubscribe header -----

    private static readonly string[] HeaderPieces =
    [
        "<https://example.org/u?id=1>", "<mailto:unsub@example.org?subject=Unsubscribe&body=x>", ", ", "<", ">", "<http://insecure.example/>", "<https://user:pw@example.org/>", "<mailto:>",
        "<mailto:a@b@c>", "<mailto:a%00b@example.org>", "<https://" + "a.b/" + "c".PadRight(3000, 'c') + ">", "<javascript:alert(1)>", "<https://>", "<<<<>>>>", "<mailto:x@y.z?subject=%ZZ>",
        "(comment <https://x/>)", "\r\n ",
    ];

    [Fact]
    public void A_Random_Unsubscribe_Header_Is_Read_Or_Ignored_Quick() => RandomHeaders(FuzzSupport.Quick * 10);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void A_Random_Unsubscribe_Header_Is_Read_Or_Ignored_Long() => RandomHeaders(FuzzSupport.Long * 5);

    private static void RandomHeaders(int rounds)
    {
        var random = new Random(3);
        for (var round = 0; round < rounds; round++)
        {
            var list = string.Concat(Enumerable.Range(0, random.Next(0, 40)).Select(_ => random.Next(6) == 0 ? FuzzSupport.Text(random, 30, controls: true) : HeaderPieces[random.Next(HeaderPieces.Length)]));
            var post = random.Next(3) == 0 ? "List-Unsubscribe=One-Click" : FuzzSupport.Text(random, 20);
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var info = UnsubscribeHeaders.Parse(list, post);

            Assert.True(watch.Elapsed < FuzzSupport.PerInput, $"round {round}");
            if (info is null)
            {
                continue;
            }

            Assert.All(info.Links, link => Assert.Equal(Uri.UriSchemeHttps, link.Scheme)); // never a plain-http, script or credential link
            Assert.All(info.Links, link => Assert.True(string.IsNullOrEmpty(link.UserInfo)));
            if (info.Mail is { } mail)
            {
                Assert.DoesNotContain(mail.Address, c => char.IsControl(c) || char.IsWhiteSpace(c));
            }
        }
    }

    [Fact]
    public void A_Pathological_Header_Is_Read_In_Linear_Time()
    {
        foreach (var header in new[] { new string('<', 7999), "<" + new string('a', 7990), string.Concat(Enumerable.Repeat("<https://a.b/>,", 500)), new string(',', 7999), "<mailto:" + new string('?', 7990) })
        {
            FuzzSupport.Within(header[..Math.Min(12, header.Length)], () => UnsubscribeHeaders.Parse(header, null));
        }
    }

    // ----- the filter script -----

    private static string Plain(Random random, int max, bool allowEmpty = false)
    {
        var text = FuzzSupport.Text(random, max).Replace('\t', ' ').Trim();
        return text.Length == 0 && !allowEmpty ? "x" : text;
    }

    private static FilterSettings RandomSettings(Random random)
    {
        var fields = Enum.GetValues<FilterField>();
        var operators = Enum.GetValues<FilterOperator>();
        var actions = Enum.GetValues<FilterActionType>();
        var rules = Enumerable.Range(0, random.Next(0, 5)).Select(i => new FilterRule(
            Plain(random, 30),
            random.Next(4) != 0,
            random.Next(2) == 0,
            [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ =>
            {
                var field = fields[random.Next(fields.Length)];
                return new FilterCondition(field, field == FilterField.Header ? "X-" + random.Next(99) : null, operators[random.Next(operators.Length)], Plain(random, 40));
            })],
            [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ =>
            {
                var type = actions[random.Next(actions.Length)];
                return new FilterAction(type, type switch
                {
                    FilterActionType.MarkRead or FilterActionType.Flag or FilterActionType.Discard => null,
                    FilterActionType.ForwardCopy => "c" + random.Next(99) + "@example.org",
                    _ => Plain(random, 30),
                });
            })],
            random.Next(3) == 0)).ToList();
        var vacation = new Vacation(random.Next(2) == 0, Plain(random, 20, true), Plain(random, 80), random.Next(1, 31), random.Next(2) == 0 ? DateTimeOffset.UnixEpoch.AddDays(random.Next(20000)) : null, null);
        return new FilterSettings(rules, vacation, new Forwarding(random.Next(2) == 0, "f" + random.Next(99) + "@example.org", random.Next(2) == 0));
    }

    [Fact]
    public void A_Script_Built_From_Any_Settings_Is_Read_Back_And_Rebuilt_The_Same_Quick() => ScriptRoundTrip(FuzzSupport.Quick);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void A_Script_Built_From_Any_Settings_Is_Read_Back_And_Rebuilt_The_Same_Long() => ScriptRoundTrip(FuzzSupport.Long);

    private static void ScriptRoundTrip(int rounds)
    {
        var random = new Random(41);
        for (var round = 0; round < rounds; round++)
        {
            var settings = RandomSettings(random);
            var script = SieveScript.Build(settings, "me@vinette.test");

            var read = SieveScript.TryRead(script);

            Assert.True(read is not null, $"round {round}: not read back: {FilterValidator.Check(settings)}");
            Assert.Equal(script, SieveScript.Build(read, "me@vinette.test"));
        }
    }

    [Fact]
    public void Settings_With_Missing_Parts_In_A_Script_Changed_By_Hand_Are_Refused_Not_A_Crash()
    {
        // The line with the settings is not covered by the hash of the script, so whoever can write to the mailbox's scripts can put anything on it.
        var script = SieveScript.Build(FilterSettings.Empty, "me@vinette.test");
        var lines = script.Split('\n');
        foreach (var json in new[]
        {
            "{\"rules\":[],\"vacation\":{\"enabled\":true,\"subject\":null,\"text\":null,\"days\":7},\"forwarding\":{\"enabled\":false,\"address\":null,\"keepCopy\":true}}",
            "{\"rules\":[null],\"vacation\":{\"enabled\":false,\"subject\":\"\",\"text\":\"\",\"days\":7},\"forwarding\":{\"enabled\":false,\"address\":\"\",\"keepCopy\":true}}",
            "{\"rules\":[{\"name\":\"a\",\"conditions\":null,\"actions\":null}],\"vacation\":{\"enabled\":false,\"subject\":\"\",\"text\":\"\",\"days\":7},\"forwarding\":{\"enabled\":false,\"address\":\"\",\"keepCopy\":true}}",
        })
        {
            lines[1] = "# settings:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            Assert.Null(SieveScript.TryRead(string.Join('\n', lines)));
        }
    }

    [Fact]
    public void A_Damaged_Script_Is_Read_Or_Refused_Quick() => DamagedScripts(FuzzSupport.Quick);

    [Fact(SkipWhen = nameof(FuzzSupport.MutationRun), SkipType = typeof(FuzzSupport), Skip = FuzzSupport.LongSkipped)]
    [Trait("Category", "Long")]
    public void A_Damaged_Script_Is_Read_Or_Refused_Long() => DamagedScripts(FuzzSupport.Long);

    private static void DamagedScripts(int rounds)
    {
        var random = new Random(43);
        string[] snippets = ["\"", "\\", "\n", "{", "}", ";", "text:\n.\n", "if ", "stop;", "redirect \"x@y.z\";", "require [", "# ", "/*", "*/", "\r\n", "allof (", "\0", "vacation :days 9999999999 "];
        for (var round = 0; round < rounds; round++)
        {
            var text = FuzzSupport.Mutate(SieveScript.Build(RandomSettings(random), "me@vinette.test"), random, snippets);
            FuzzSupport.Within($"round {round}", () => SieveScript.TryRead(text));
        }
    }
}
