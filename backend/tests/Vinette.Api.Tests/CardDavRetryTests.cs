using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Contacts;
using Vinette.Core.Contacts;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>A connection the address book server has already closed fails once: reads try again, changes never repeat.</summary>
public sealed class CardDavRetryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Flaky(Func<HttpRequestMessage, int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method.Method);
            return Task.FromResult(answer(request, Methods.Count));
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static CardDavContactBook Book(HttpMessageHandler handler) =>
        new(new Clients(handler), Options.Create(new ContactsOptions { Enabled = true, Url = "http://book.invalid/{user}/", CacheSeconds = 0 }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CardDavContactBook>.Instance);

    private static HttpResponseMessage AddressBook() => new(HttpStatusCode.MultiStatus)
    {
        Content = new StringContent("""<?xml version="1.0"?><D:multistatus xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:carddav"><D:response><D:href>/someone%40vinette.test/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/><C:addressbook/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>"""),
    };

    private static MailCredentials Someone() => new("session", "someone@vinette.test", "pw");

    [Fact]
    public async Task The_Password_Of_An_Extra_Account_Is_Never_Sent_To_The_Address_Book_Server()
    {
        var handler = new Flaky((_, _) => AddressBook());
        var route = new MailRoute("work", "imap.example.org", 993, Vinette.Core.ConnectionSecurity.Tls, "smtp.example.org", 587, Vinette.Core.ConnectionSecurity.StartTls);

        _ = await Assert.ThrowsAsync<ContactsUnavailableException>(() => Book(handler).ListAsync(new MailCredentials("s#a1", "me@work.example", "foreign-pw", Route: route), Token));

        Assert.Empty(handler.Methods); // nothing was sent anywhere
    }

    [Fact]
    public async Task A_Read_That_Hits_A_Closed_Connection_Is_Tried_Again()
    {
        var handler = new Flaky((_, n) => n == 1 ? throw new HttpRequestException("The response ended prematurely.") : new HttpResponseMessage(HttpStatusCode.NotFound));

        await Assert.ThrowsAnyAsync<Exception>(() => Book(handler).ListAsync(Someone(), Token));

        Assert.True(handler.Methods.Count >= 2, "the first failed call was not repeated");
        Assert.Equal(handler.Methods[0], handler.Methods[1]);
    }

    [Fact]
    public async Task A_Read_That_Keeps_Failing_Is_Reported_As_Unavailable()
    {
        var handler = new Flaky((_, _) => throw new HttpRequestException("down"));

        await Assert.ThrowsAsync<ContactsUnavailableException>(() => Book(handler).ListAsync(Someone(), Token));

        Assert.Equal(2, handler.Methods.Count);
    }

    [Fact]
    public async Task A_Change_Is_Never_Repeated()
    {
        var handler = new Flaky((request, _) => request.Method == HttpMethod.Put ? throw new HttpRequestException("down") : AddressBook());

        await Assert.ThrowsAnyAsync<Exception>(() => Book(handler).CreateAsync(Someone(), new ContactInput("Анна", [new ContactEmail("anna@example.org", "work")], [], "", "", []), Token));

        Assert.Equal(1, handler.Methods.Count(m => m == "PUT"));
    }
}
