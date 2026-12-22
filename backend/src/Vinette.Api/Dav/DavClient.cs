using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Vinette.Core.Mail;
using Vinette.Core.Telemetry;

namespace Vinette.Api.Dav;

/// <summary>An answer of a WebDAV server.</summary>
/// <param name="Status">The status.</param>
/// <param name="Body">The body as text; empty for a change (PUT, DELETE).</param>
/// <param name="ETag">The version of the resource, if the server says it.</param>
internal sealed record DavAnswer(HttpStatusCode Status, string Body, string? ETag)
{
    public bool Success => (int)Status is >= 200 and < 300;
}

/// <summary>One <c>response</c> of a multi-status answer with the properties the server found (status 200).</summary>
internal sealed class DavResponse(string href, IReadOnlyDictionary<XName, XElement> props)
{
    public string Href { get; } = href;

    public bool Has(XName property) => props.ContainsKey(property);

    public XElement? Element(XName property) => props.TryGetValue(property, out var element) ? element : null;

    public string? Prop(XName name) => props.TryGetValue(name, out var element) ? element.Value : null;

    public string? HrefIn(XName name) => props.TryGetValue(name, out var element) ? element.Element(DavClient.Dav + "href")?.Value.Trim() : null;
}

/// <summary>
/// The WebDAV part a CalDAV client needs: requests as the signed-in mailbox (HTTP Basic with the login and the password of the session), the XML of
/// multi-status answers read without DTDs or external entities, and the rule that an address the server hands out must be on the host that was
/// configured (a server must not send Vinette, which holds the password, elsewhere). Nothing a resource holds is logged.
/// </summary>
/// <param name="clients">Makes the HTTP client (no redirects, no proxy).</param>
/// <param name="clientName">The name of that client.</param>
/// <param name="enabled">Whether the service is set up at all.</param>
/// <param name="timeout">How long one call may take.</param>
/// <param name="logger">Where a refused sign-in or an unreachable server is noted (never what a resource holds).</param>
/// <param name="unavailable">Makes the exception to throw when the server cannot be used.</param>
internal sealed partial class DavClient(IHttpClientFactory clients, string clientName, bool enabled, TimeSpan timeout, ILogger logger, Func<string, Exception?, Exception> unavailable)
{
    public static readonly XNamespace Dav = "DAV:";

    private const int MaxAnswerBytes = 64 * 1024 * 1024;

    public Exception Unavailable(int status) => unavailable("The server answered " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".", null);

    public Exception Unavailable(string reason) => unavailable(reason, null);

    public static Uri AsCollection(Uri uri) => uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;

    /// <summary>An address the server gave, made absolute; refused when it leads to another host.</summary>
    public Uri Resolve(Uri from, string href) => TryResolve(from, href) ?? throw unavailable("The server pointed to another host.", null);

    private static Uri? TryResolve(Uri from, string href)
    {
        var uri = new Uri(from, href);
        return uri.Scheme == from.Scheme && uri.Host == from.Host && uri.Port == from.Port ? uri : null;
    }

    /// <summary>The name of a resource (its last path segment) if it is directly in the collection; null for the collection itself or something deeper.</summary>
    public static string? ResourceName(Uri collection, string href)
    {
        var uri = TryResolve(collection, href);
        if (uri is null)
        {
            return null;
        }

        var path = uri.AbsolutePath;
        if (!path.StartsWith(collection.AbsolutePath, StringComparison.Ordinal) || path.EndsWith('/'))
        {
            return null;
        }

        var name = Uri.UnescapeDataString(path[collection.AbsolutePath.Length..]);
        return name.Length is 0 or > 200 || name.Contains('/', StringComparison.Ordinal) || name.Any(char.IsControl) ? null : name;
    }

    public async Task<DavAnswer> SendAsync(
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
        if (!enabled || credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            throw unavailable("Not available in this sign-in mode.", null);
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

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        // A quiet connection that the server has already closed fails the first read once; reads are safe to repeat, changes are not.
        var attempts = method == HttpMethod.Get || method.Method is "PROPFIND" or "REPORT" ? 2 : 1;
        // The operation of the span is the HTTP method from a short fixed list, never the address or the collection.
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Dav, method.Method is "GET" or "PUT" or "DELETE" or "PROPFIND" or "REPORT" or "MKCALENDAR" or "MKCOL" or "PROPPATCH" ? method.Method.ToLowerInvariant() : "other");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var answer = await SendOnceAsync().ConfigureAwait(false);
                call.Finish(ExternalCalls.Outcomes.Ok);
                return answer;
            }
            catch (HttpRequestException) when (attempt < attempts && !cancellationToken.IsCancellationRequested)
            {
                call.Retry();
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                call.Finish(ExternalCalls.Outcomes.Cancelled);
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                call.Finish(exception is HttpRequestException ? ExternalCalls.Outcomes.Error : ExternalCalls.Outcomes.Timeout);
                ServerFailed(logger, exception.GetType().Name);
                throw unavailable("The server could not be reached.", exception);
            }
        }

        async Task<DavAnswer> SendOnceAsync()
        {
            using var request = Build();
            using var response = await clients.CreateClient(clientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var text = method == HttpMethod.Put || method == HttpMethod.Delete ? string.Empty : await ReadBoundedAsync(response, limit.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                ServerAnswered(logger, (int)response.StatusCode);
                throw Unavailable((int)response.StatusCode);
            }

            return new DavAnswer(response.StatusCode, text, response.Headers.ETag?.ToString());
        }
    }

    private async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + n > MaxAnswerBytes)
            {
                throw unavailable("The server sent too much.", null);
            }

            memory.Write(buffer, 0, n);
        }

        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    /// <summary>The responses of a multi-status answer. The XML is read without DTDs or external entities.</summary>
    public List<DavResponse> Responses(string xml)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxAnswerBytes });
            document = XDocument.Load(reader);
        }
        catch (XmlException exception)
        {
            throw unavailable("The server sent something that is not XML.", exception);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The calendar server answered {Status}: it did not take the sign-in (check Calendar:Url and that it accepts the mailbox's login)")]
    private static partial void ServerAnswered(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The calendar server could not be reached ({Reason})")]
    private static partial void ServerFailed(ILogger logger, string reason);
}
