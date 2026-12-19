using System.Text;
using Vinette.Core.Mail;

namespace Vinette.Core.Tests;

/// <summary>The mbox format of the folder export and import (VIN-232): what is written is read back as it was, and a hostile or damaged file does no harm.</summary>
public sealed class MboxTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<List<MboxMessage>> ReadAllAsync(string file, long max = 1024 * 1024)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(file));
        var all = new List<MboxMessage>();
        await foreach (var message in Mbox.ReadAsync(stream, max, Token))
        {
            all.Add(message);
        }

        return all;
    }

    [Fact]
    public async Task What_Is_Written_Is_Read_Back_Byte_For_Byte_With_Its_From_Lines()
    {
        var one = Encoding.UTF8.GetBytes("From: a@example.org\r\nSubject: \u041f\u0440\u0438\u0432\u0435\u0442\r\n\r\nHello\r\nFrom the start\r\n>From quoted\r\n");
        var two = Encoding.UTF8.GetBytes("From: b@example.org\nSubject: Two\n\nno final newline");
        using var output = new MemoryStream();
        await Mbox.WriteAsync(output, one, new DateTimeOffset(2026, 10, 12, 9, 0, 0, TimeSpan.Zero), seen: true, Token);
        await Mbox.WriteAsync(output, two, new DateTimeOffset(2026, 10, 13, 9, 5, 7, TimeSpan.Zero), seen: false, Token);
        output.Position = 0;

        var read = new List<MboxMessage>();
        await foreach (var message in Mbox.ReadAsync(output, 1024 * 1024, Token))
        {
            read.Add(message);
        }

        Assert.Equal(2, read.Count);
        Assert.True(read[0].Seen);
        Assert.Equal(new DateTimeOffset(2026, 10, 12, 9, 0, 0, TimeSpan.Zero), read[0].Date);
        Assert.Contains("Hello\r\nFrom the start\r\n>From quoted\r\n", Encoding.UTF8.GetString(read[0].Content), StringComparison.Ordinal);
        Assert.EndsWith("\r\n>From quoted\r\n", Encoding.UTF8.GetString(read[0].Content), StringComparison.Ordinal);
        Assert.False(read[1].Seen);
        Assert.Equal("From: b@example.org\nSubject: Two\n\nno final newline\n", Encoding.UTF8.GetString(read[1].Content));
    }

    [Fact]
    public async Task A_From_Line_In_The_Body_Does_Not_Split_The_Mail()
    {
        using var output = new MemoryStream();
        await Mbox.WriteAsync(output, Encoding.UTF8.GetBytes("Subject: x\n\ntext\n\nFrom me to you\n"), DateTimeOffset.UnixEpoch, seen: false, Token);
        output.Position = 0;
        var text = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("\n>From me to you\n", text, StringComparison.Ordinal);

        var read = await ReadAllAsync(text);
        Assert.Single(read);
        Assert.Contains("\nFrom me to you\n", Encoding.UTF8.GetString(read[0].Content), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Read_Mark_Of_Other_Programs_Is_Understood()
    {
        var read = await ReadAllAsync("From a Mon Oct 12 09:00:00 2026\nStatus: RO\nSubject: a\n\nx\n\nFrom b Mon Oct 12 09:00:00 2026\nX-Mozilla-Status: 0001\nSubject: b\n\ny\n\nFrom c Mon Oct 12 09:00:00 2026\nSubject: c\n\nz\n");

        Assert.Equal([true, true, false], read.Select(m => m.Seen));
    }

    [Fact]
    public async Task A_Mail_Over_The_Limit_Is_Reported_And_Not_Kept_And_The_Next_One_Is_Read()
    {
        var read = await ReadAllAsync("From a Mon Oct 12 09:00:00 2026\nSubject: big\n\n" + new string('x', 5000) + "\n\nFrom b Mon Oct 12 09:00:00 2026\nSubject: small\n\nok\n", max: 1000);

        Assert.Equal(2, read.Count);
        Assert.True(read[0].TooLarge);
        Assert.Empty(read[0].Content);
        Assert.False(read[1].TooLarge);
        Assert.Contains("small", Encoding.UTF8.GetString(read[1].Content), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_File_That_Is_Not_Mbox_Is_Refused()
    {
        await Assert.ThrowsAsync<FormatException>(() => ReadAllAsync("<html><script>alert(1)</script></html>\n"));
    }

    [Fact]
    public async Task One_Endless_Line_Does_Not_Fill_The_Memory()
    {
        var read = await ReadAllAsync("From a Mon Oct 12 09:00:00 2026\nSubject: a\n\n" + new string('y', 5 * 1024 * 1024), max: 2 * 1024 * 1024);

        Assert.Single(read);
        Assert.True(read[0].TooLarge);
    }

    [Fact]
    public async Task An_Empty_File_Holds_No_Mail()
    {
        Assert.Empty(await ReadAllAsync(string.Empty));
        Assert.Empty(await ReadAllAsync("\n\n"));
    }
}
