using Vinette.Core.Contacts;

namespace Vinette.Core.Tests;

/// <summary>Reading and writing vCards (VIN-223): what is shown, what is kept, and what a hostile card cannot do.</summary>
public sealed class VCardCodecTests
{
    private const string Rich =
        "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:abc-1\r\nFN:Анна Смирнова\r\nN:Смирнова;Анна;;;\r\n" +
        "EMAIL;TYPE=INTERNET,WORK:anna@example.org\r\nitem1.EMAIL;TYPE=HOME:anna.home@example.org\r\n" +
        "TEL;TYPE=CELL;VALUE=uri:tel:+7 495 000\r\nORG:Ромашка\\, ООО;Отдел\r\nNOTE:Строка 1\\nСтрока 2\r\n" +
        "CATEGORIES:Клиенты,Москва\r\nBDAY:1990-05-17\r\nPHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQSkZJRgABAQ\r\n AAAA\r\nEND:VCARD\r\n";

    [Fact]
    public void A_Card_Is_Read_Into_What_Is_Shown()
    {
        var c = VCardCodec.Parse("a.vcf", "\"1\"", Rich)!;

        Assert.Equal("a.vcf", c.Id);
        Assert.Equal("\"1\"", c.ETag);
        Assert.Equal("abc-1", c.Uid);
        Assert.Equal("Анна Смирнова", c.Name);
        Assert.Equal([new ContactEmail("anna@example.org", "work"), new ContactEmail("anna.home@example.org", "home")], c.Emails);
        Assert.Equal([new ContactPhone("+7 495 000", "cell")], c.Phones);
        Assert.Equal("Ромашка, ООО, Отдел", c.Organization);
        Assert.Equal("Строка 1\nСтрока 2", c.Note);
        Assert.Equal(["Клиенты", "Москва"], c.Groups);
    }

    [Fact]
    public void A_Folded_Line_Is_Joined_And_A_Card_Without_FN_Gets_Its_Name_From_N_Or_The_Address()
    {
        var folded = VCardCodec.Parse("b.vcf", null, "BEGIN:VCARD\nVERSION:3.0\nFN:Очень длинное\n  имя\nEND:VCARD\n")!;
        var fromN = VCardCodec.Parse("c.vcf", null, "BEGIN:VCARD\nVERSION:3.0\nN:Smith;John;Q;Dr.;\nEND:VCARD\n")!;
        var fromMail = VCardCodec.Parse("d.vcf", null, "BEGIN:VCARD\nVERSION:3.0\nEMAIL:x@example.org\nEND:VCARD\n")!;

        Assert.Equal("Очень длинное имя", folded.Name);
        Assert.Equal("Dr. John Q Smith", fromN.Name);
        Assert.Equal("x@example.org", fromMail.Name);
        Assert.Equal("d.vcf", fromMail.Uid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a card")]
    [InlineData("BEGIN:VCALENDAR\nEND:VCALENDAR")]
    [InlineData("BEGIN:VCARD\nVERSION:3.0\nEND:VCARD")]
    public void What_Is_Not_A_Contact_Is_Not_Read(string text) => Assert.Null(VCardCodec.Parse("x.vcf", null, text));

    [Fact]
    public void A_Huge_Card_Is_Not_Read()
    {
        var huge = "BEGIN:VCARD\nFN:X\nNOTE:" + new string('a', VCardCodec.MaxCardLength) + "\nEND:VCARD";

        Assert.Null(VCardCodec.Parse("x.vcf", null, huge));
    }

    [Fact]
    public void Too_Many_Addresses_Are_Cut_And_A_Long_Name_Is_Shortened()
    {
        var many = string.Concat(Enumerable.Range(0, 100).Select(i => $"EMAIL:p{i}@example.org\n"));
        var c = VCardCodec.Parse("x.vcf", null, $"BEGIN:VCARD\nFN:{new string('я', 1000)}\n{many}END:VCARD")!;

        Assert.Equal(ContactInput.MaxItems, c.Emails.Count);
        Assert.Equal(ContactInput.MaxTextLength, c.Name.Length);
    }

    private static ContactInput Input(string name = "Анна", string note = "") =>
        new(name, [new ContactEmail("a@example.org", "work")], [], string.Empty, note, ["Клиенты"]);

    [Fact]
    public void What_Is_Written_Is_Read_Back_The_Same()
    {
        var input = new ContactInput("Анна Смирнова", [new ContactEmail("a@example.org", "home")], [new ContactPhone("+7 1", "fax")], "Ромашка; ООО", "а,б;в\nг\\д", ["Один", "Два, три"]);

        var c = VCardCodec.Parse("u.vcf", null, VCardCodec.Write("u", input))!;

        Assert.Equal(input.Name, c.Name);
        Assert.Equal(input.Emails, c.Emails);
        Assert.Equal(input.Phones, c.Phones);
        Assert.Equal("Ромашка; ООО", c.Organization);
        Assert.Equal(input.Note, c.Note);
        Assert.Equal(input.Groups, c.Groups);
    }

    [Fact]
    public void A_Line_Break_In_A_Value_Cannot_Add_A_Property_To_The_Card()
    {
        var card = VCardCodec.Write("u", Input(note: "x\r\nEMAIL:evil@example.org\r\nEND:VCARD"));

        var c = VCardCodec.Parse("u.vcf", null, card)!;

        Assert.Equal([new ContactEmail("a@example.org", "work")], c.Emails);
        Assert.DoesNotContain("\r\nEMAIL:evil", card, StringComparison.Ordinal);
    }

    [Fact]
    public void A_File_Is_Split_Into_Its_Cards_And_What_Lies_Between_Is_Dropped()
    {
        var cards = VCardCodec.SplitCards("preface\nBEGIN:VCARD\nFN:A\nEND:VCARD\ngarbage\r\nbegin:vcard\r\nFN:B\r\nend:vcard\r\nBEGIN:VCARD\nFN:cut off");

        Assert.Equal(2, cards.Count);
        Assert.Equal("BEGIN:VCARD\r\nFN:A\r\nEND:VCARD\r\n", cards[0]);
        Assert.Contains("FN:B", cards[1], StringComparison.Ordinal);
    }

    [Fact]
    public void A_File_With_Too_Many_Cards_Is_Cut_One_Past_The_Limit_So_That_It_Can_Be_Told()
    {
        var file = string.Concat(Enumerable.Repeat("BEGIN:VCARD\nFN:A\nEND:VCARD\n", VCardCodec.MaxImportCards + 50));

        Assert.Equal(VCardCodec.MaxImportCards + 1, VCardCodec.SplitCards(file).Count);
    }

    [Fact]
    public void A_Card_Without_A_UID_Gets_One_And_One_With_It_Is_Left_Alone()
    {
        var plain = "BEGIN:VCARD\r\nFN:A\r\nEND:VCARD\r\n";
        var withUid = "BEGIN:VCARD\r\nUID:keep\r\nFN:A\r\nEND:VCARD\r\n";

        Assert.Equal("new-id", VCardCodec.Parse("x.vcf", null, VCardCodec.EnsureUid(plain, "new-id"))!.Uid);
        Assert.Equal(withUid, VCardCodec.EnsureUid(withUid, "new-id"));
    }

    [Fact]
    public void Lines_Are_Folded_At_75_Octets_Without_Cutting_A_Character()
    {
        var card = VCardCodec.Write("u", Input(name: string.Concat(Enumerable.Repeat("Я", 120))));

        foreach (var line in card.Split("\r\n"))
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(line) <= 75, line);
        }

        Assert.Equal(new string('Я', 120), VCardCodec.Parse("u.vcf", null, card)!.Name);
    }

    [Fact]
    public void A_Change_Keeps_Unknown_Properties_The_Version_And_The_N_That_Still_Fits()
    {
        var card = VCardCodec.Write("abc-1", Input(name: "Анна Смирнова"), Rich);

        Assert.Contains("BDAY:1990-05-17", card, StringComparison.Ordinal);
        Assert.Contains("PHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQSkZJRgABAQAAAA", card.Replace("\r\n ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("VERSION:3.0", card, StringComparison.Ordinal);
        Assert.Contains("N:Смирнова;Анна;;;", card, StringComparison.Ordinal);
        Assert.DoesNotContain("anna.home@example.org", card, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Card_Of_Version_4_Stays_Version_4_And_Has_No_INTERNET_Type()
    {
        var card = VCardCodec.Write("u", Input(), "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Анна\r\nEND:VCARD\r\n");

        Assert.Contains("VERSION:4.0", card, StringComparison.Ordinal);
        Assert.Contains("EMAIL;TYPE=WORK:a@example.org", card, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "a@example.org", "work", false)]
    [InlineData("Анна", "not-an-address", null, false)]
    [InlineData("Анна", "a@example.org", "evil", false)]
    [InlineData("Анна", "a@example.org", "work", true)]
    public void Input_Is_Checked(string name, string email, string? type, bool valid)
    {
        var input = new ContactInput(name, [new ContactEmail(email, type)], [], string.Empty, string.Empty, []);

        Assert.Equal(valid, input.IsValid(out _));
    }
}
