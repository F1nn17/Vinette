using System.Text.RegularExpressions;
using Vinette.Core.Contacts;

namespace Vinette.Core.Tests;

/// <summary>The exact cards Vinette writes and the edges of what it reads from a card (VIN-317).</summary>
public sealed class VCardBoundsTests
{
    private static string Lines(params string[] lines) => string.Concat(lines.Select(l => l + "\r\n"));

    private static string Card(params string[] lines) => Lines(["BEGIN:VCARD", .. lines, "END:VCARD"]);

    private static Contact Read(params string[] lines) => VCardCodec.Parse("id.vcf", null, Card(lines))!;

    private static string Write(ContactInput input, string? existing = null) =>
        Regex.Replace(VCardCodec.Write("u", input, existing), @"REV:\d{8}T\d{6}Z", "REV:now");

    private static ContactInput Input(string name = "Anna Maria Smith", string organization = "", string note = "", IReadOnlyList<string>? groups = null) =>
        new(name, [new ContactEmail(" a@example.org ")], [new ContactPhone(" +1 ", "ce ll;x-2")], organization, note, groups ?? []);

    [Fact]
    public void A_New_Card_Is_Written_Line_For_Line()
    {
        Assert.Equal(
            Card("VERSION:3.0", "PRODID:-//Vinette//Contacts//EN", "UID:u", "FN:Anna Maria Smith", "N:Smith;Anna Maria;;;", "EMAIL;TYPE=INTERNET:a@example.org", "TEL;TYPE=CELLX-2:+1", "REV:now"),
            Write(Input()));
    }

    [Fact]
    public void What_The_User_Filled_In_Is_Written_And_A_One_Word_Name_Is_A_Given_Name()
    {
        var text = Write(Input("Anna", " Org, Ltd ", " note ", [" One ", "Two;3"]));

        Assert.Contains(Lines("FN:Anna", "N:;Anna;;;"), text, StringComparison.Ordinal);
        Assert.Contains(Lines("ORG:Org\\, Ltd", "NOTE: note ", "CATEGORIES:One,Two\\;3", "REV:now"), text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Line_Break_Of_Any_Kind_Is_Written_As_One()
    {
        Assert.Contains("NOTE:a\\nb\\nc\\nd\\\\\r\n", Write(Input(note: "a\r\nb\nc\rd\\")), StringComparison.Ordinal);
    }

    [Fact]
    public void Lines_Are_Folded_Only_Beyond_75_Octets()
    {
        var full = new string('a', 75 - "FN:".Length);

        Assert.Contains("\r\nFN:" + full + "\r\n", Write(Input(full)), StringComparison.Ordinal);
        Assert.Contains("\r\nFN:" + full + "\r\n " + new string('b', 74) + "\r\n bbb\r\n", Write(Input(full + new string('b', 77))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("VERSION:2.1", "VERSION:2.1")]
    [InlineData("VERSION:5.0", "VERSION:3.0")]
    [InlineData("X-VERSION:4.0", "VERSION:3.0")]
    public void The_Version_Of_A_Card_Is_Kept_When_It_Is_Known(string stored, string written) =>
        Assert.Contains("\r\n" + written + "\r\n", Write(Input(), Card(stored)), StringComparison.Ordinal);

    [Fact]
    public void A_Changed_Name_Gets_A_New_N_And_Only_Lines_Of_The_Card_Itself_Are_Kept()
    {
        var existing = Card("VERSION:3.0", "FN:Old Name", "N:Name;Old;;;", "item1.X-KEEP:1") + "X-AFTER:2\r\n";

        var text = Write(Input("New Name"), existing);

        Assert.Contains(Lines("FN:New Name", "N:Name;New;;;"), text, StringComparison.Ordinal);
        Assert.Contains(Lines("REV:now", "item1.X-KEEP:1", "END:VCARD"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("X-AFTER", text, StringComparison.Ordinal);
    }

    [Fact]
    public void What_Is_Not_A_Card_Keeps_Nothing()
    {
        Assert.DoesNotContain("X-KEEP", Write(Input(), "X-KEEP:1\r\nX-KEEP:2\r\n"), StringComparison.Ordinal);
        Assert.Contains("X-KEEP:2", Write(Input(), "BEGIN:VCARD\r\nX-KEEP:2\r\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("X-KEEP", Write(Input(), Card("X-KEEP:" + new string('x', VCardCodec.MaxCardLength))), StringComparison.Ordinal);
    }

    [Fact]
    public void The_First_Of_A_Property_Written_Twice_Wins_And_Groups_Add_Up()
    {
        var c = Read("UID:one", "UID:two", "FN:First", "FN:Second", "ORG:;Dept;", "ORG:Other", "NOTE:n1", "NOTE:n2", "CATEGORIES:a,, ,b", "CATEGORIES:A,c");

        Assert.Equal(("one", "First", "Dept", "n1"), (c.Uid, c.Name, c.Organization, c.Note));
        Assert.Equal(["a", "b", "c"], c.Groups);
        Assert.Equal("First Smith", Read("N:Smith;First", "N:Jones;Second").Name);
    }

    [Fact]
    public void A_Card_Without_A_Name_Takes_It_From_N_Then_From_The_Company()
    {
        Assert.Equal("Given Family", Read("FN: ", "N:Family;Given", "ORG:Company").Name);
        Assert.Equal("Company", Read("N:;;;;", "ORG:Company", "EMAIL:a@example.org").Name);
        Assert.Equal("a@example.org", Read("EMAIL:a@example.org").Name);
    }

    [Theory]
    [InlineData("TEL;TYPE=mobile", "cell")]
    [InlineData("TEL;X-MOBILE", "cell")]
    [InlineData("TEL;TYPE=pager", "")]
    [InlineData("TEL;TYPE=WORK", "work")]
    [InlineData("EMAIL;TYPE=mobile", "")]
    [InlineData("EMAIL", "")]
    public void The_Kind_Of_A_Number_Or_Address_Is_Taken_From_Its_Parameters(string head, string type)
    {
        var c = Read("FN:x", head + ":v");

        Assert.Equal(type, c.Phones.Count > 0 ? c.Phones[0].Type : c.Emails[0].Type);
    }

    [Fact]
    public void Numbers_Are_Bounded_And_Long_Texts_Are_Cut_At_The_Limit()
    {
        var c = Read(["FN:" + new string('n', ContactInput.MaxTextLength), "NOTE:" + new string('t', ContactInput.MaxNoteLength + 1), .. Enumerable.Range(0, 25).Select(i => "TEL:" + i)]);

        Assert.Equal(ContactInput.MaxItems, c.Phones.Count);
        Assert.Equal(ContactInput.MaxTextLength, c.Name.Length);
        Assert.Equal(ContactInput.MaxNoteLength, c.Note.Length);
    }

    [Fact]
    public void A_Card_Of_The_Largest_Size_Is_Read_And_Split()
    {
        var head = Card("FN:x", "NOTE:");
        var card = head.Replace("NOTE:", "NOTE:" + new string('a', VCardCodec.MaxCardLength - head.Length), StringComparison.Ordinal);

        Assert.Equal(VCardCodec.MaxCardLength, card.Length);
        Assert.NotNull(VCardCodec.Parse("x.vcf", null, card));
    }

    [Fact]
    public void A_Card_That_Grows_Too_Big_Is_Marked_And_The_Next_One_Is_Taken()
    {
        var big = "BEGIN:VCARD\r\nNOTE:" + new string('a', VCardCodec.MaxCardLength) + "\r\nEND:VCARD\r\n";

        var cards = VCardCodec.SplitCards(big + Card("FN:next"));

        Assert.Equal([string.Empty, Card("FN:next")], cards);
    }

    [Fact]
    public void Odd_Lines_Are_Joined_Or_Skipped()
    {
        var c = VCardCodec.Parse("x.vcf", null, "BEGIN:VCARD\n\n.FN:Do\n\n t\nno colon\n:no name\nEMAIL;X=\"a:b\":a@example.org\nNOTE:end\\\nEND:VCARD")!;

        Assert.Equal("Dot", c.Name);
        Assert.Equal("a@example.org", c.Emails.Single().Value);
        Assert.Equal("end\\", c.Note);
    }

    [Fact]
    public void A_Card_Of_Too_Many_Lines_Is_Not_Read_To_Its_End()
    {
        var c = Read(["FN:x", .. Enumerable.Repeat("X-N:1", 5000), "NOTE:late"]);

        Assert.Equal(string.Empty, c.Note);
    }

    [Fact]
    public void A_Uid_Is_Added_Before_The_End_And_Only_To_A_Card_That_Ends()
    {
        Assert.Equal(Card("FN:A", "UID:a\\,b"), VCardCodec.EnsureUid(Card("FN:A"), "a,b"));
        Assert.Equal("FN:A", VCardCodec.EnsureUid("FN:A", "u"));
    }
}
