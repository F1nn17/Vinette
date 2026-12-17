using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;
using Vinette.Core.Contacts;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>The contacts endpoints through the real application with a stand-in for the CardDAV server: the shapes, the refusals and the use of contacts in the suggestions of recipients.</summary>
public sealed class ContactsApiTests : IDisposable
{
    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
    }

    private sealed class FakeBook : IContactBook
    {
        public bool Enabled { get; set; } = true;

        public bool Down { get; set; }

        public List<Contact> Items { get; } = [];

        public string? LastEtag { get; private set; }

        private int counter;

        private void Check()
        {
            if (Down)
            {
                throw new ContactsUnavailableException("down");
            }
        }

        public Task<IReadOnlyList<Contact>> ListAsync(MailCredentials credentials, CancellationToken cancellationToken)
        {
            Check();
            return Task.FromResult<IReadOnlyList<Contact>>([.. Items.OrderBy(c => c.Name, StringComparer.InvariantCultureIgnoreCase)]);
        }

        public Task<Contact> GetAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
        {
            Check();
            return Task.FromResult(Items.FirstOrDefault(c => c.Id == id) ?? throw new ContactNotFoundException());
        }

        public Task<Contact> CreateAsync(MailCredentials credentials, ContactInput input, CancellationToken cancellationToken)
        {
            Check();
            var id = $"c{++counter}.vcf";
            var made = Make(id, "\"1\"", input);
            Items.Add(made);
            return Task.FromResult(made);
        }

        public Task<Contact> UpdateAsync(MailCredentials credentials, string id, ContactInput input, string? etag, CancellationToken cancellationToken)
        {
            Check();
            var old = Items.FirstOrDefault(c => c.Id == id) ?? throw new ContactNotFoundException();
            LastEtag = etag;
            if (etag is not null && etag != old.ETag)
            {
                throw new ContactChangedException();
            }

            Items.Remove(old);
            var changed = Make(id, "\"2\"", input);
            Items.Add(changed);
            return Task.FromResult(changed);
        }

        public List<string> Imported { get; } = [];

        public Task<ContactsImported> ImportAsync(MailCredentials credentials, IReadOnlyList<string> cards, CancellationToken cancellationToken)
        {
            Check();
            Imported.AddRange(cards);
            return Task.FromResult(new ContactsImported(cards.Count - 1, 1, 0));
        }

        public Task<string> ExportAsync(MailCredentials credentials, string? group, CancellationToken cancellationToken)
        {
            Check();
            return Task.FromResult($"BEGIN:VCARD\r\nFN:{group ?? "all"}\r\nEND:VCARD\r\n");
        }

        public Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken)
        {
            Check();
            _ = Items.RemoveAll(c => c.Id == id) > 0 ? true : throw new ContactNotFoundException();
            return Task.CompletedTask;
        }

        public static Contact Make(string id, string etag, ContactInput i) => new(id, etag, id, i.Name, i.Emails, i.Phones, i.Organization, i.Note, i.Groups);
    }

    private sealed class FakeSuggestions : IRecipientSuggestions
    {
        public Task<IReadOnlyList<MailAddressInfo>> SuggestAsync(MailCredentials credentials, string query, int count, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailAddressInfo>>([new MailAddressInfo("Анна из почты", "anna@example.org"), new MailAddressInfo("Борис", "boris@example.org")]);

        public Task<IReadOnlyList<KnownRecipient>> LookupAsync(MailCredentials credentials, IReadOnlyList<string> addresses, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<KnownRecipient>>([]);

        public void Remember(string mailbox, IEnumerable<MailAddressInfo> recipients)
        {
        }
    }

    private readonly FakeBook book = new();
    private readonly WebApplicationFactory<Program> factory;

    public ContactsApiTests() =>
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
                services.RemoveAll<IContactBook>();
                services.AddSingleton<IContactBook>(book);
                services.RemoveAll<IRecipientSuggestions>();
                services.AddSingleton<IRecipientSuggestions, FakeSuggestions>();
            }));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private sealed record User(HttpClient Http, string Session);

    private async Task<User> SignInAsync()
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = "alice@vinette.test", password = "pw", rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(User user, HttpMethod method, string url, object? body = null)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static object Body(string name, string? email = "a@example.org", string[]? groups = null, string? etag = null) => new
    {
        name,
        emails = email is null ? [] : new[] { new { value = email, type = "work" } },
        phones = Array.Empty<object>(),
        organization = "",
        note = "",
        groups = groups ?? [],
        etag,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Client_Is_Told_Whether_There_Is_An_Address_Book(bool enabled)
    {
        book.Enabled = enabled;
        var user = await SignInAsync();

        var (_, me) = await CallAsync(user, HttpMethod.Get, "/api/v1/me");

        Assert.Equal(enabled, me.GetProperty("canUseContacts").GetBoolean());
    }

    [Fact]
    public async Task The_Address_Book_Needs_A_Session()
    {
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await http.GetAsync(new Uri("/api/v1/contacts", UriKind.Relative), Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Where_The_Address_Book_Is_Not_Set_Up_Every_Call_Says_So()
    {
        book.Enabled = false;
        var user = await SignInAsync();

        var (list, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts");
        var (create, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body("Анна"));

        Assert.Equal(HttpStatusCode.NotFound, list);
        Assert.Equal("contacts_disabled", body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, create);
    }

    [Fact]
    public async Task A_Contact_Is_Made_Read_Changed_And_Deleted()
    {
        var user = await SignInAsync();

        var (made, created) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body("Анна", groups: ["Клиенты"]));
        var id = created.GetProperty("id").GetString()!;
        var (got, read) = await CallAsync(user, HttpMethod.Get, $"/api/v1/contacts/{id}");
        var (changed, after) = await CallAsync(user, HttpMethod.Put, $"/api/v1/contacts/{id}", Body("Анна Петрова", etag: "\"1\""));
        var (deleted, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/contacts/{id}");

        Assert.Equal(HttpStatusCode.Created, made);
        Assert.Equal("Клиенты", created.GetProperty("groups")[0].GetString());
        Assert.Equal(HttpStatusCode.OK, got);
        Assert.Equal("Анна", read.GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.OK, changed);
        Assert.Equal("Анна Петрова", after.GetProperty("name").GetString());
        Assert.Equal("\"1\"", book.LastEtag);
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        Assert.Empty(book.Items);
    }

    [Fact]
    public async Task A_Change_On_A_Stale_Version_Is_A_Conflict_And_An_Unknown_Contact_Is_Not_Found()
    {
        var user = await SignInAsync();
        var (_, created) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body("Анна"));
        var id = created.GetProperty("id").GetString()!;

        var (stale, body) = await CallAsync(user, HttpMethod.Put, $"/api/v1/contacts/{id}", Body("Анна", etag: "\"old\""));
        var (missing, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts/nobody.vcf");

        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal("contact_changed", body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing);
    }

    [Theory]
    [InlineData("", "a@example.org")]
    [InlineData("Анна", "not-an-address")]
    public async Task What_Cannot_Be_Kept_Is_Refused(string name, string email)
    {
        var user = await SignInAsync();

        var (status, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body(name, email));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(book.Items);
    }

    [Fact]
    public async Task The_List_Can_Be_Searched_Filtered_By_Group_And_Cut_In_Pages_And_Names_All_Groups()
    {
        var user = await SignInAsync();
        await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body("Борис", "boris@example.org", ["Друзья"]));
        await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body("Анна", "anna@example.org", ["Клиенты", "Друзья"]));
        await CallAsync(user, HttpMethod.Post, "/api/v1/contacts", Body("Виктор", "viktor@work.test", ["Клиенты"]));

        var (_, all) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts");
        var (_, found) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts?q=WORK.test");
        var (_, group) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts?group=клиенты");
        var (_, page) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts?limit=1&offset=1");
        var (bad, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts?limit=0");

        Assert.Equal(["Анна", "Борис", "Виктор"], all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(["Друзья", "Клиенты"], all.GetProperty("groups").EnumerateArray().Select(g => g.GetString()));
        Assert.Equal("Виктор", Assert.Single(found.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(["Анна", "Виктор"], group.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(3, page.GetProperty("total").GetInt32());
        Assert.Equal("Борис", Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, bad);
    }

    [Fact]
    public async Task A_File_Is_Imported_Card_By_Card_And_Reports_What_It_Did()
    {
        var user = await SignInAsync();
        var file = "junk\nBEGIN:VCARD\nFN:A\nEND:VCARD\nBEGIN:VCARD\nFN:B\nEND:VCARD\n";

        var (status, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts/import", new { vCard = file });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, book.Imported.Count);
        Assert.Equal([1, 1, 0], [body.GetProperty("imported").GetInt32(), body.GetProperty("skipped").GetInt32(), body.GetProperty("failed").GetInt32()]);
    }

    [Fact]
    public async Task A_File_Without_A_Card_Or_With_Too_Many_Is_Refused()
    {
        var user = await SignInAsync();
        var many = string.Concat(Enumerable.Repeat("BEGIN:VCARD\nFN:A\nEND:VCARD\n", VCardCodec.MaxImportCards + 5));

        var (none, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts/import", new { vCard = "hello" });
        var (big, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/contacts/import", new { vCard = many });

        Assert.Equal(HttpStatusCode.BadRequest, none);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big);
        Assert.Empty(book.Imported);
    }

    [Fact]
    public async Task The_Book_Is_Exported_As_A_Download_That_Is_Never_Shown_Inline()
    {
        var user = await SignInAsync();

        using var response = await CsrfClient.SendAsync(user.Http, HttpMethod.Get, "/api/v1/contacts/export?group=Клиенты", Token, null, user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/vcard", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("contacts.vcf", response.Content.Headers.ContentDisposition?.FileName);
        Assert.Contains("nosniff", response.Headers.GetValues("X-Content-Type-Options"));
        Assert.Contains("FN:Клиенты", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Address_Book_That_Is_Down_Is_503_With_A_Plain_Code()
    {
        book.Down = true;
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/contacts");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("contacts_unavailable", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Contacts_Come_First_In_The_Suggestions_Without_Repeats()
    {
        book.Items.Add(FakeBook.Make("1.vcf", "\"1\"", new ContactInput("Анна Смирнова", [new ContactEmail("anna@example.org"), new ContactEmail("anna@work.test")], [], "", "", [])));
        var user = await SignInAsync();

        var (_, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/recipients/suggestions?q=анна");
        var (_, other) = await CallAsync(user, HttpMethod.Get, "/api/v1/recipients/suggestions?q=anna");

        var people = body.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("name").GetString(), i.GetProperty("address").GetString())).ToArray();
        Assert.Equal([("Анна Смирнова", "anna@example.org"), ("Анна Смирнова", "anna@work.test"), ("Борис", "boris@example.org")], people);
        Assert.Equal("anna@example.org", other.GetProperty("items")[0].GetProperty("address").GetString());
    }

    [Fact]
    public async Task An_Address_Book_That_Is_Down_Does_Not_Spoil_The_Suggestions()
    {
        book.Down = true;
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/recipients/suggestions?q=a");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, body.GetProperty("items").GetArrayLength());
    }
}
