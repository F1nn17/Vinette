using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Contacts;
using Vinette.Core.Contacts;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>The address book against a real CardDAV server (Radicale): finding the address book, reading, making, changing and deleting cards, and what a change keeps.</summary>
[Integration]
[Collection(RadicaleFixture.CollectionName)]
public sealed class CardDavContactBookIntegrationTests(RadicaleFixture radicale)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Clients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
    }

    private CardDavContactBook Book(int cacheSeconds = 0) =>
        new(new Clients(), Options.Create(new ContactsOptions { Enabled = true, Url = radicale.UrlTemplate, CacheSeconds = cacheSeconds }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CardDavContactBook>.Instance);

    private static MailCredentials Someone() => new("session", $"user-{Guid.NewGuid():N}@vinette.test", "pw");

    private static ContactInput Anna(string name = "Анна Смирнова") => new(
        name,
        [new ContactEmail("anna@example.org", "work"), new ContactEmail("anna.home@example.org", "home")],
        [new ContactPhone("+7 495 000-00-00", "cell")],
        "Ромашка, ООО",
        "Строка 1\nСтрока 2, с запятой; и точкой",
        ["Клиенты", "Москва"]);

    [Fact]
    public async Task A_New_User_Gets_An_Address_Book_And_Starts_Empty()
    {
        var book = Book();

        var list = await book.ListAsync(Someone(), Token);

        Assert.Empty(list);
    }

    [Fact]
    public async Task A_Contact_Is_Made_Read_Back_Whole_And_Listed()
    {
        var book = Book();
        var who = Someone();

        var made = await book.CreateAsync(who, Anna(), Token);
        var read = await book.GetAsync(who, made.Id, Token);
        var list = await book.ListAsync(who, Token);

        Assert.EndsWith(".vcf", made.Id, StringComparison.Ordinal);
        Assert.NotNull(read.ETag);
        Assert.Equal("Анна Смирнова", read.Name);
        Assert.Equal([new ContactEmail("anna@example.org", "work"), new ContactEmail("anna.home@example.org", "home")], read.Emails);
        Assert.Equal([new ContactPhone("+7 495 000-00-00", "cell")], read.Phones);
        Assert.Equal("Ромашка, ООО", read.Organization);
        Assert.Equal("Строка 1\nСтрока 2, с запятой; и точкой", read.Note);
        Assert.Equal(["Клиенты", "Москва"], read.Groups);
        Assert.Equal(made.Id, Assert.Single(list).Id);
    }

    [Fact]
    public async Task The_List_Is_By_Name_Whatever_The_Order_Of_Making()
    {
        var book = Book();
        var who = Someone();
        await book.CreateAsync(who, Anna("Борис"), Token);
        await book.CreateAsync(who, Anna("Алла"), Token);
        await book.CreateAsync(who, Anna("Виктор"), Token);

        var names = (await book.ListAsync(who, Token)).Select(c => c.Name);

        Assert.Equal(["Алла", "Борис", "Виктор"], names);
    }

    [Fact]
    public async Task A_Change_Keeps_What_Vinette_Does_Not_Show_And_Moves_The_Version_On()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Anna(), Token);

        // Another program adds a birthday to the card on the server.
        var (url, _) = await ServerCardAsync(who, made.Id);
        var original = await RawAsync(who, url);
        await PutRawAsync(who, url, original.Replace("END:VCARD", "BDAY:1990-05-17\r\nX-OTHER-PROGRAM:keep me\r\nEND:VCARD", StringComparison.Ordinal), made.ETag!);
        var current = await book.GetAsync(who, made.Id, Token);

        var changed = await book.UpdateAsync(who, made.Id, Anna("Анна Петрова") with { Note = "новая" }, current.ETag, Token);
        var raw = await RawAsync(who, url);

        Assert.NotEqual(current.ETag, changed.ETag);
        Assert.Equal("Анна Петрова", changed.Name);
        Assert.Equal("новая", changed.Note);
        Assert.Contains("BDAY:1990-05-17", raw, StringComparison.Ordinal);
        Assert.Contains("X-OTHER-PROGRAM:keep me", raw, StringComparison.Ordinal);
        Assert.Equal(made.Uid, changed.Uid);
    }

    [Fact]
    public async Task A_Change_Made_On_A_Stale_Version_Is_Refused_And_Nothing_Is_Overwritten()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Anna(), Token);
        await book.UpdateAsync(who, made.Id, Anna("Первая правка"), made.ETag, Token);

        await Assert.ThrowsAsync<ContactChangedException>(() => book.UpdateAsync(who, made.Id, Anna("Вторая правка"), made.ETag, Token));

        Assert.Equal("Первая правка", (await book.GetAsync(who, made.Id, Token)).Name);
    }

    [Fact]
    public async Task A_Contact_Is_Deleted_And_Then_Is_Not_There()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Anna(), Token);

        await book.DeleteAsync(who, made.Id, made.ETag, Token);

        await Assert.ThrowsAsync<ContactNotFoundException>(() => book.GetAsync(who, made.Id, Token));
        await Assert.ThrowsAsync<ContactNotFoundException>(() => book.DeleteAsync(who, made.Id, null, Token));
        Assert.Empty(await book.ListAsync(who, Token));
    }

    [Fact]
    public async Task Deleting_A_Stale_Version_Is_Refused()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Anna(), Token);
        await book.UpdateAsync(who, made.Id, Anna("Правка"), made.ETag, Token);

        await Assert.ThrowsAsync<ContactChangedException>(() => book.DeleteAsync(who, made.Id, made.ETag, Token));

        Assert.Single(await book.ListAsync(who, Token));
    }

    [Fact]
    public async Task One_Users_Contacts_Are_Not_Another_Users()
    {
        var book = Book();
        var alice = Someone();
        var bob = Someone();
        await book.CreateAsync(alice, Anna(), Token);

        Assert.Empty(await book.ListAsync(bob, Token));
    }

    [Fact]
    public async Task The_List_Is_Remembered_And_A_Change_In_Vinette_Shows_At_Once()
    {
        var book = Book(cacheSeconds: 60);
        var who = Someone();
        Assert.Empty(await book.ListAsync(who, Token));

        await book.CreateAsync(who, Anna(), Token);

        Assert.Single(await book.ListAsync(who, Token));
    }

    [Fact]
    public async Task A_Server_That_Cannot_Be_Reached_Is_Reported_As_Unavailable()
    {
        var book = new CardDavContactBook(new Clients(), Options.Create(new ContactsOptions { Enabled = true, Url = "http://127.0.0.1:1/{user}/", Timeout = TimeSpan.FromSeconds(2) }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CardDavContactBook>.Instance);

        await Assert.ThrowsAsync<ContactsUnavailableException>(() => book.ListAsync(Someone(), Token));
    }

    private const string FileOfThree =
        "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:imp-1\r\nFN:Анна\r\nEMAIL:anna@example.org\r\nBDAY:1990-05-17\r\nPHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQSkZJRgAB\r\nEND:VCARD\r\n" +
        "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Борис\r\nEMAIL:boris@example.org\r\nEND:VCARD\r\n" +
        "BEGIN:VCARD\r\nVERSION:3.0\r\nNOTE:no name and no address\r\nEND:VCARD\r\n";

    [Fact]
    public async Task A_File_Is_Imported_Whole_Twice_Is_Harmless_And_What_Is_Not_A_Contact_Is_Counted()
    {
        var book = Book();
        var who = Someone();
        var cards = VCardCodec.SplitCards(FileOfThree);

        var first = await book.ImportAsync(who, cards, Token);
        var second = await book.ImportAsync(who, cards, Token);

        Assert.Equal(new ContactsImported(2, 0, 1), first);
        Assert.Equal(new ContactsImported(0, 2, 1), second);
        Assert.Equal(["Анна", "Борис"], (await book.ListAsync(who, Token)).Select(c => c.Name));
    }

    [Fact]
    public async Task An_Imported_Card_Keeps_Its_Photo_And_Birthday_And_A_Card_With_A_Known_Address_Is_Skipped()
    {
        var book = Book();
        var who = Someone();
        await book.CreateAsync(who, Anna(), Token); // has anna@example.org

        var result = await book.ImportAsync(who, VCardCodec.SplitCards(FileOfThree), Token);
        var exported = await book.ExportAsync(who, null, Token);

        Assert.Equal(new ContactsImported(1, 1, 1), result);
        Assert.DoesNotContain("PHOTO", exported, StringComparison.Ordinal); // the one with the photo was the one skipped
        Assert.Contains("Борис", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Photo_And_Birthday_Survive_An_Import_And_An_Export_Of_One_Group()
    {
        var book = Book();
        var who = Someone();
        var withGroup = FileOfThree.Replace("FN:Анна\r\n", "FN:Анна\r\nCATEGORIES:Клиенты\r\n", StringComparison.Ordinal);
        await book.ImportAsync(who, VCardCodec.SplitCards(withGroup), Token);

        var group = await book.ExportAsync(who, "клиенты", Token);
        var everything = await book.ExportAsync(who, null, Token);

        Assert.Contains("BDAY:1990-05-17", group, StringComparison.Ordinal);
        Assert.Contains("PHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQSkZJRgAB", group, StringComparison.Ordinal);
        Assert.DoesNotContain("Борис", group, StringComparison.Ordinal);
        Assert.Equal(2, everything.Split("BEGIN:VCARD").Length - 1);
        Assert.Single(VCardCodec.SplitCards(group));
    }

    // The server's own view of a card, to prove what is stored.
    private async Task<(Uri Url, string Id)> ServerCardAsync(MailCredentials who, string id)
    {
        var url = new Uri(radicale.UrlTemplate.Replace("{user}", Uri.EscapeDataString(who.Address), StringComparison.Ordinal) + "contacts/" + Uri.EscapeDataString(id));
        await Task.CompletedTask;
        return (url, id);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, Uri url, MailCredentials who)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(who.Address + ":" + who.Password)));
        return request;
    }

    private static async Task<string> RawAsync(MailCredentials who, Uri url)
    {
        using var http = new HttpClient();
        using var response = await http.SendAsync(Authorized(HttpMethod.Get, url, who), Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Token);
    }

    private static async Task PutRawAsync(MailCredentials who, Uri url, string card, string etag)
    {
        using var http = new HttpClient();
        using var request = Authorized(HttpMethod.Put, url, who);
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        request.Content = new StringContent(card, System.Text.Encoding.UTF8, "text/vcard");
        using var response = await http.SendAsync(request, Token);
        response.EnsureSuccessStatusCode();
    }
}
