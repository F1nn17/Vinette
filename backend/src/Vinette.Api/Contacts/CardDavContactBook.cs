using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Contacts;
using Vinette.Core.Mail;

namespace Vinette.Api.Contacts;

/// <summary>
/// The address book on a CardDAV server (RFC 6352), as the signed-in mailbox (HTTP Basic with the login and the password of the session). Finds the
/// address book from <see cref="ContactsOptions.Url"/> (principal, home set, first address book; makes <c>contacts</c> if there is none), reads
/// and writes cards with their ETags, and remembers the list of a mailbox for <see cref="ContactsOptions.CacheSeconds"/>. Nothing a card holds
/// is logged. Every address the server hands out must be on the host that was configured.
/// </summary>
public sealed partial class CardDavContactBook(IHttpClientFactory clients, IOptions<ContactsOptions> options, IMemoryCache cache, ILogger<CardDavContactBook> logger) : IContactBook
{
    /// <summary>The name of the HTTP client (no redirects, no proxy).</summary>
    public const string ClientName = "carddav";

    private const int MaxAnswerBytes = 64 * 1024 * 1024;
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Card = "urn:ietf:params:xml:ns:carddav";

    private readonly ContactsOptions settings = options.Value;

    public bool Enabled => settings.Enabled;

    public async Task<IReadOnlyList<Contact>> ListAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        var key = ListKey(credentials);
        if (settings.CacheSeconds > 0 && cache.TryGetValue(key, out IReadOnlyList<Contact>? known) && known is not null)
        {
            return known;
        }

        var list = (await ReadAllAsync(credentials, cancellationToken).ConfigureAwait(false)).Select(c => c.Contact).Take(settings.MaxContacts).ToList();
        list.Sort((a, b) => StringComparer.InvariantCultureIgnoreCase.Compare(a.Name, b.Name));
        if (settings.CacheSeconds > 0)
        {
            _ = cache.Set(key, (IReadOnlyList<Contact>)list, TimeSpan.FromSeconds(settings.CacheSeconds));
        }

        return list;
    }

    /// <summary>Every card of the book with its text, read afresh (one REPORT).</summary>
    private async Task<List<(Contact Contact, string Raw)>> ReadAllAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        var book = await BookAsync(credentials, cancellationToken).ConfigureAwait(false);
        const string body = """<?xml version="1.0" encoding="utf-8"?><C:addressbook-query xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:carddav"><D:prop><D:getetag/><C:address-data/></D:prop></C:addressbook-query>""";
        var answer = await SendAsync(credentials, new HttpMethod("REPORT"), book, body, depth: "1", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.MultiStatus)
        {
            throw Unavailable((int)answer.Status);
        }

        var all = new List<(Contact, string)>();
        foreach (var response in Responses(answer.Body))
        {
            if (response.Prop(Card + "address-data") is not { Length: > 0 } text || ResourceName(book, response.Href) is not { } id)
            {
                continue;
            }

            if (VCardCodec.Parse(id, response.Prop(Dav + "getetag"), text) is { } contact)
            {
                all.Add((contact, text));
            }
        }

        return all;
    }

    public async Task<ContactsImported> ImportAsync(MailCredentials credentials, IReadOnlyList<string> cards, CancellationToken cancellationToken)
    {
        var existing = await ReadAllAsync(credentials, cancellationToken).ConfigureAwait(false);
        var uids = existing.Select(c => c.Contact.Uid).ToHashSet(StringComparer.Ordinal);
        var addresses = existing.SelectMany(c => c.Contact.Emails).Select(e => e.Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        int imported = 0, skipped = 0, failed = 0;
        foreach (var raw in cards)
        {
            var card = raw.Length == 0 ? raw : VCardCodec.EnsureUid(raw, Guid.NewGuid().ToString("D"));
            var parsed = card.Length == 0 ? null : VCardCodec.Parse("import.vcf", null, card);
            if (parsed is null)
            {
                failed++;
                continue;
            }

            if (uids.Contains(parsed.Uid) || parsed.Emails.Any(e => addresses.Contains(e.Value.ToLowerInvariant())))
            {
                skipped++;
                continue;
            }

            var (status, _) = await PutAsync(credentials, Guid.NewGuid().ToString("D") + ".vcf", card, ifMatch: null, ifNoneMatch: "*", cancellationToken).ConfigureAwait(false);
            if (status == HttpStatusCode.PreconditionFailed)
            {
                failed++;
                continue;
            }

            imported++;
            _ = uids.Add(parsed.Uid);
            foreach (var e in parsed.Emails)
            {
                _ = addresses.Add(e.Value.ToLowerInvariant());
            }
        }

        Forget(credentials);
        return new ContactsImported(imported, skipped, failed);
    }

    public async Task<string> ExportAsync(MailCredentials credentials, string? group, CancellationToken cancellationToken)
    {
        var all = await ReadAllAsync(credentials, cancellationToken).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (var (contact, raw) in all.OrderBy(c => c.Contact.Name, StringComparer.InvariantCultureIgnoreCase))
        {
            if (!string.IsNullOrEmpty(group) && !contact.Groups.Contains(group, StringComparer.CurrentCultureIgnoreCase))
            {
                continue;
            }

            _ = sb.Append(raw.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Replace("\n", "\r\n", StringComparison.Ordinal)).Append("\r\n");
        }

        return sb.ToString();
    }

    public async Task<Contact> GetAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        var (text, etag) = await ReadCardAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        return VCardCodec.Parse(id, etag, text) ?? throw new ContactNotFoundException();
    }

    public async Task<Contact> CreateAsync(MailCredentials credentials, ContactInput input, CancellationToken cancellationToken)
    {
        var uid = Guid.NewGuid().ToString("D");
        var id = uid + ".vcf";
        var card = VCardCodec.Write(uid, input);
        var (status, etag) = await PutAsync(credentials, id, card, ifMatch: null, ifNoneMatch: "*", cancellationToken).ConfigureAwait(false);
        Forget(credentials);
        if (status == HttpStatusCode.PreconditionFailed)
        {
            throw new ContactChangedException();
        }

        etag ??= (await ReadCardAsync(credentials, id, cancellationToken).ConfigureAwait(false)).ETag;
        return VCardCodec.Parse(id, etag, card) ?? throw Unavailable(500);
    }

    public async Task<Contact> UpdateAsync(MailCredentials credentials, string id, ContactInput input, string? etag, CancellationToken cancellationToken)
    {
        var (existing, current) = await ReadCardAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        if (etag is not null && current is not null && etag != current)
        {
            throw new ContactChangedException();
        }

        var uid = VCardCodec.Parse(id, current, existing)?.Uid ?? id;
        var card = VCardCodec.Write(uid, input, existing);
        var (status, written) = await PutAsync(credentials, id, card, ifMatch: current ?? etag, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
        Forget(credentials);
        if (status == HttpStatusCode.PreconditionFailed)
        {
            throw new ContactChangedException();
        }

        if (status == HttpStatusCode.NotFound)
        {
            throw new ContactNotFoundException();
        }

        written ??= (await ReadCardAsync(credentials, id, cancellationToken).ConfigureAwait(false)).ETag;
        return VCardCodec.Parse(id, written, card) ?? throw Unavailable(500);
    }

    public async Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken)
    {
        var book = await BookAsync(credentials, cancellationToken).ConfigureAwait(false);
        var answer = await SendAsync(credentials, HttpMethod.Delete, Card_(book, id), null, ifMatch: etag, cancellationToken: cancellationToken).ConfigureAwait(false);
        Forget(credentials);
        switch (answer.Status)
        {
            case HttpStatusCode.NotFound:
                throw new ContactNotFoundException();
            case HttpStatusCode.PreconditionFailed:
                throw new ContactChangedException();
            default:
                if (!answer.Success)
                {
                    throw Unavailable((int)answer.Status);
                }

                break;
        }
    }

    private async Task<(string Text, string? ETag)> ReadCardAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        var book = await BookAsync(credentials, cancellationToken).ConfigureAwait(false);
        var answer = await SendAsync(credentials, HttpMethod.Get, Card_(book, id), null, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.Status == HttpStatusCode.NotFound)
        {
            throw new ContactNotFoundException();
        }

        return answer.Success ? (answer.Body, answer.ETag) : throw Unavailable((int)answer.Status);
    }

    private async Task<(HttpStatusCode Status, string? ETag)> PutAsync(MailCredentials credentials, string id, string card, string? ifMatch, string? ifNoneMatch, CancellationToken cancellationToken)
    {
        var book = await BookAsync(credentials, cancellationToken).ConfigureAwait(false);
        var answer = await SendAsync(credentials, HttpMethod.Put, Card_(book, id), card, contentType: "text/vcard; charset=utf-8", ifMatch: ifMatch, ifNoneMatch: ifNoneMatch, cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer.Status is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound || answer.Success
            ? (answer.Status, answer.ETag)
            : throw Unavailable((int)answer.Status);
    }

    private static Uri Card_(Uri book, string id) => new(book, Uri.EscapeDataString(id));

    private static string ListKey(MailCredentials credentials) => "contacts:list:" + credentials.Address.ToLowerInvariant();

    private void Forget(MailCredentials credentials) => cache.Remove(ListKey(credentials));

    // ----- finding the address book -----

    private async Task<Uri> BookAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        var key = "contacts:book:" + credentials.Address.ToLowerInvariant();
        if (cache.TryGetValue(key, out Uri? known) && known is not null)
        {
            return known;
        }

        var found = await DiscoverAsync(credentials, cancellationToken).ConfigureAwait(false);
        _ = cache.Set(key, found, TimeSpan.FromMinutes(10));
        return found;
    }

    private async Task<Uri> DiscoverAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        var root = RootFor(credentials.Address);
        const string first = """<?xml version="1.0" encoding="utf-8"?><D:propfind xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:carddav"><D:prop><D:resourcetype/><D:current-user-principal/><C:addressbook-home-set/></D:prop></D:propfind>""";
        var answer = await SendAsync(credentials, new HttpMethod("PROPFIND"), root, first, depth: "0", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.MultiStatus)
        {
            throw Unavailable((int)answer.Status);
        }

        var self = Responses(answer.Body).FirstOrDefault();
        if (self is not null && self.IsAddressBook)
        {
            return AsCollection(root);
        }

        var home = self?.HrefIn(Card + "addressbook-home-set");
        if (home is null && self?.HrefIn(Dav + "current-user-principal") is { } principal)
        {
            var second = await SendAsync(credentials, new HttpMethod("PROPFIND"), Resolve(root, principal), first, depth: "0", cancellationToken: cancellationToken).ConfigureAwait(false);
            home = second.Status == HttpStatusCode.MultiStatus ? Responses(second.Body).FirstOrDefault()?.HrefIn(Card + "addressbook-home-set") : null;
        }

        var homeUri = AsCollection(home is null ? root : Resolve(root, home));
        const string list = """<?xml version="1.0" encoding="utf-8"?><D:propfind xmlns:D="DAV:"><D:prop><D:resourcetype/></D:prop></D:propfind>""";
        var books = await SendAsync(credentials, new HttpMethod("PROPFIND"), homeUri, list, depth: "1", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (books.Status != HttpStatusCode.MultiStatus)
        {
            throw Unavailable((int)books.Status);
        }

        var book = Responses(books.Body).FirstOrDefault(r => r.IsAddressBook);
        if (book is not null)
        {
            return AsCollection(Resolve(homeUri, book.Href));
        }

        // A fresh account has no address book: make the one every client expects.
        var made = new Uri(homeUri, "contacts/");
        const string make = """<?xml version="1.0" encoding="utf-8"?><D:mkcol xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:carddav"><D:set><D:prop><D:resourcetype><D:collection/><C:addressbook/></D:resourcetype><D:displayname>Contacts</D:displayname></D:prop></D:set></D:mkcol>""";
        var created = await SendAsync(credentials, new HttpMethod("MKCOL"), made, make, cancellationToken: cancellationToken).ConfigureAwait(false);
        return created.Success || created.Status == HttpStatusCode.MethodNotAllowed ? made : throw Unavailable((int)created.Status);
    }

    private Uri RootFor(string address)
    {
        var text = (settings.Url ?? string.Empty).Replace("{user}", Uri.EscapeDataString(address), StringComparison.Ordinal);
        return AsCollection(new Uri(text, UriKind.Absolute));
    }

    private static Uri AsCollection(Uri uri) => uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;

    /// <summary>An address the server gave, made absolute; refused when it leads to another host (a server must not send Vinette, which holds the password, elsewhere).</summary>
    private static Uri Resolve(Uri from, string href)
    {
        var uri = new Uri(from, href);
        return uri.Scheme == from.Scheme && uri.Host == from.Host && uri.Port == from.Port
            ? uri
            : throw new ContactsUnavailableException("The address book server pointed to another host.");
    }

    /// <summary>The name of a card (its last path segment) if it is directly in the book; null for the book itself or something deeper.</summary>
    private static string? ResourceName(Uri book, string href)
    {
        Uri uri;
        try
        {
            uri = Resolve(book, href);
        }
        catch (ContactsUnavailableException)
        {
            return null;
        }

        var path = uri.AbsolutePath;
        if (!path.StartsWith(book.AbsolutePath, StringComparison.Ordinal) || path.EndsWith('/'))
        {
            return null;
        }

        var rest = path[book.AbsolutePath.Length..];
        var name = Uri.UnescapeDataString(rest);
        return name.Length is 0 or > 200 || name.Contains('/', StringComparison.Ordinal) || name.Any(char.IsControl) ? null : name;
    }

    // ----- HTTP -----

    private sealed record Answer(HttpStatusCode Status, string Body, string? ETag)
    {
        public bool Success => (int)Status is >= 200 and < 300;
    }

    private async Task<Answer> SendAsync(
        MailCredentials credentials,
        HttpMethod method,
        Uri uri,
        string? body,
        string? depth = null,
        string? contentType = null,
        string? ifMatch = null,
        string? ifNoneMatch = null,
        CancellationToken cancellationToken = default)
    {
        if (!settings.Enabled || credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            throw new ContactsUnavailableException("The address book is not available in this sign-in mode.");
        }

        HttpRequestMessage Build()
        {
            var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.Address + ":" + credentials.Password)));
            if (depth is not null)
            {
                request.Headers.Add("Depth", depth);
            }

            if (ifMatch is not null)
            {
                _ = request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            if (ifNoneMatch is not null)
            {
                _ = request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }

            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue(contentType?.Split(';')[0] ?? "application/xml") { CharSet = "utf-8" });
            }
            return request;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);
        // A quiet connection that the server has already closed fails the first read once; reads are safe to repeat, changes are not.
        var attempts = method == HttpMethod.Get || method.Method is "PROPFIND" or "REPORT" ? 2 : 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync().ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < attempts && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                ServerFailed(logger, exception.GetType().Name);
                throw new ContactsUnavailableException("The address book server could not be reached.", exception);
            }
        }

        async Task<Answer> SendOnceAsync()
        {
            using var request = Build();
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var text = method == HttpMethod.Put || method == HttpMethod.Delete ? string.Empty : await ReadBoundedAsync(response, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                ServerAnswered(logger, (int)response.StatusCode);
                throw Unavailable((int)response.StatusCode);
            }

            return new Answer(response.StatusCode, text, response.Headers.ETag?.ToString());
        }
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + n > MaxAnswerBytes)
            {
                throw new ContactsUnavailableException("The address book server sent too much.");
            }

            memory.Write(buffer, 0, n);
        }

        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    private static ContactsUnavailableException Unavailable(int status) => new("The address book server answered " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");

    // ----- WebDAV XML -----

    private sealed class DavResponse(string href, IReadOnlyDictionary<XName, XElement> props)
    {
        public string Href { get; } = href;

        public bool IsAddressBook => props.TryGetValue(Dav + "resourcetype", out var type) && type.Element(Card + "addressbook") is not null;

        public string? Prop(XName name) => props.TryGetValue(name, out var element) ? element.Value : null;

        public string? HrefIn(XName name) => props.TryGetValue(name, out var element) ? element.Element(Dav + "href")?.Value.Trim() : null;
    }

    /// <summary>The responses of a multi-status answer, with the properties the server found (status 200). The XML is read without DTDs or external entities.</summary>
    private static List<DavResponse> Responses(string xml)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxAnswerBytes });
            document = XDocument.Load(reader);
        }
        catch (XmlException exception)
        {
            throw new ContactsUnavailableException("The address book server sent something that is not XML.", exception);
        }

        var result = new List<DavResponse>();
        foreach (var response in document.Descendants(Dav + "response"))
        {
            var href = response.Element(Dav + "href")?.Value.Trim();
            if (string.IsNullOrEmpty(href))
            {
                continue;
            }

            var props = new Dictionary<XName, XElement>();
            foreach (var stat in response.Elements(Dav + "propstat").Where(s => s.Element(Dav + "status")?.Value.Contains(" 200", StringComparison.Ordinal) == true))
            {
                foreach (var prop in stat.Elements(Dav + "prop").Elements())
                {
                    props[prop.Name] = prop;
                }
            }

            result.Add(new DavResponse(href, props));
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The address book server answered {Status}: it did not take the sign-in (check Contacts:Url and that it accepts the mailbox's login)")]
    private static partial void ServerAnswered(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The address book server could not be reached ({Reason})")]
    private static partial void ServerFailed(ILogger logger, string reason);
}
