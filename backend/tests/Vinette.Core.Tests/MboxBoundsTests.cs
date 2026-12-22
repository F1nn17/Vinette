using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

/// <summary>The exact form of the mbox files Vinette writes and the edges of what it reads (VIN-317).</summary>
public sealed class MboxBoundsTests
{
    private const string From = "From a Mon Oct 12 09:00:00 2026\n";

    private static readonly DateTimeOffset Date = new(2026, 10, 12, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<List<MboxMessage>> ReadAsync(string file, long max = 1024 * 1024)
    {
        using var stream = new MemoryStream(Encoding.Latin1.GetBytes(file));
        var all = new List<MboxMessage>();
        await foreach (var message in Mbox.ReadAsync(stream, max, Token))
        {
            all.Add(message);
        }

        return all;
    }

    private static async Task<string> WriteAsync(string mail, bool seen)
    {
        using var output = new MemoryStream();
        await Mbox.WriteAsync(output, Encoding.Latin1.GetBytes(mail), Date, seen, Token);
        return Encoding.Latin1.GetString(output.ToArray());
    }

    private static string Text(MboxMessage message) => Encoding.Latin1.GetString(message.Content);

    private const string Line = "From MAILER-DAEMON Mon Oct 12 09:00:00 2026\n";

    [Theory]
    [InlineData("Subject: a\n\nbody\n", "Subject: a\n\nbody\n\n")]
    [InlineData("Subject: a\n\nbody", "Subject: a\n\nbody\n\n")]
    [InlineData("Subject: a\n\nFrom x\n>From y\n>>From z\n>Frog\n", "Subject: a\n\n>From x\n>>From y\n>>>From z\n>Frog\n\n")]
    [InlineData("", "\n")]
    public async Task A_Mail_Is_Written_Byte_For_Byte(string mail, string written) => Assert.Equal(Line + written, await WriteAsync(mail, seen: false));

    [Theory]
    [InlineData("Subject: a\n\nx\n", true)]
    [InlineData("\nStatus: in the body\n", true)]
    [InlineData("\r\nStatus: in the body\n", true)]
    [InlineData("Status", true)] // no colon: not the header
    [InlineData("status: O\n\nx\n", false)]
    [InlineData("Subject: a\nStatus:\n", false)]
    [InlineData("Subject: a\r\nStatus: O\r\n", false)]
    public async Task The_Read_Mark_Is_Added_Only_When_The_Headers_Have_No_Status(string mail, bool added) =>
        Assert.Equal(added, (await WriteAsync(mail, seen: true)).StartsWith(Line + "Status: RO\n", StringComparison.Ordinal));

    [Fact]
    public async Task Nothing_Is_Written_Or_Read_Without_A_Stream()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Mbox.WriteAsync(null!, "x"u8.ToArray(), Date, seen: false, Token));
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            await foreach (var message in Mbox.ReadAsync(null!, 1, Token))
            {
                Assert.Fail("read");
            }
        });
    }

    [Theory]
    [InlineData("Subject: a\n\nb\n\n\n", "Subject: a\n\nb\n\n")] // only the last blank line separates
    [InlineData("Subject: a\r\n\r\nb\r\n\r\n", "Subject: a\r\n\r\nb\r\n")]
    [InlineData("Subject: a\n\n\n\nb\n", "Subject: a\n\n\n\nb\n")]
    [InlineData("a\n\r \nb\nx\r\n", "a\n\r \nb\nx\r\n")] // two bytes that are not a line end do not make a line blank
    [InlineData(">\n>Frog\n>From a\n>>From b\n", ">\n>Frog\nFrom a\n>From b\n")]
    public async Task Blank_And_Escaped_Lines_Are_Read_As_Written(string body, string content) =>
        Assert.Equal(content, Text(Assert.Single(await ReadAsync(From + body))));

    [Fact]
    public async Task A_From_Line_Needs_A_Blank_Line_Before_It()
    {
        var read = await ReadAsync(From + "a\n" + From + "b\n\r\n" + From + "c\n");

        Assert.Equal(2, read.Count);
        Assert.Equal("a\n" + From + "b\n", Text(read[0]));
    }

    [Fact]
    public async Task A_Mail_Right_After_Another_From_Line_Is_Empty()
    {
        var read = await ReadAsync(From + "\n" + From);

        Assert.Equal(2, read.Count);
        Assert.All(read, m => Assert.Empty(m.Content));
    }

    [Fact]
    public async Task The_Limit_Counts_The_Bytes_Of_The_Mail_And_Keeps_Nothing_Beyond_It()
    {
        var exact = Assert.Single(await ReadAsync(From + "abcd\nefgh\n", max: 10));
        var over = Assert.Single(await ReadAsync(From + "abcd\nefgh\nij\nk\n", max: 9));

        Assert.False(exact.TooLarge);
        Assert.Equal(10, exact.Content.Length);
        Assert.True(over.TooLarge);
        Assert.False(over.Seen);
        Assert.Empty(over.Content);
        Assert.Equal(Date, over.Date);
    }

    [Theory]
    [InlineData("From MAILER-DAEMON Mon Oct 12 09:00:00 2026", "2026-10-12T09:00:00+00:00")]
    [InlineData("From Oct 12 09:00:00 2026", null)] // too short to hold a date and a sender
    [InlineData("From a b Mon Oct 05 09:00:00 2026\r", "2026-10-05T09:00:00+00:00")]
    [InlineData("From a Tue Oct 12 09:00:00 2026", null)] // the day of the week is wrong
    public async Task The_Date_Of_The_From_Line_Is_Read_In_Utc(string line, string? date)
    {
        var read = Assert.Single(await ReadAsync(line + "\nx\n"));

        Assert.Equal(date, read.Date?.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Status: RO\n", true)]
    [InlineData("status: R\r\n", true)]
    [InlineData("Status: O\n", false)]
    [InlineData("Subject: R\n", false)]
    [InlineData("X-Mozilla-Status: 0003\n", true)]
    [InlineData("X-Mozilla-Status: 0002\n", false)]
    [InlineData("X-Mozilla-Status: zz\n", false)]
    [InlineData("Subject: a\n\nStatus: RO\n", false)]
    [InlineData("Subject: a\r\n\r\nStatus: RO\n", false)]
    public async Task A_Mail_Is_Read_Only_When_Its_Headers_Say_So(string headers, bool seen) =>
        Assert.Equal(seen, Assert.Single(await ReadAsync(From + headers)).Seen);

    [Fact]
    public async Task A_Line_That_Crosses_The_Read_Buffer_Stays_One_Line()
    {
        var body = new string('a', 200_000) + "\n" + new string('b', 70_000);

        var read = Assert.Single(await ReadAsync(From + body));

        Assert.Equal(body + "\n", Text(read));
    }

    [Fact]
    public async Task A_Line_Longer_Than_A_Megabyte_Is_Cut_Without_Losing_A_Byte()
    {
        var body = new string('a', (1024 * 1024) + 100_000) + "\n\n" + From + "next\n";

        var read = await ReadAsync(From + body, max: 4 * 1024 * 1024);

        Assert.Equal(2, read.Count);
        Assert.Equal((1024 * 1024) + 100_000 + 1, read[0].Content.Length);
        Assert.Equal("next\n", Text(read[1]));
    }
}
