using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail.Images;

/// <summary>Leaves a mailing list with one POST (RFC 8058), made by the server, never by the browser.</summary>
public interface IUnsubscribePoster
{
    /// <summary>Whether the server may make the POST at all (the administrator may forbid the application to open connections for a message).</summary>
    bool Enabled { get; }

    /// <summary>
    /// Posts <c>List-Unsubscribe=One-Click</c> to <paramref name="address"/> (https only, a public address, an allowed port, no redirect followed, no cookies,
    /// no referrer) and says whether the sender answered with success (2xx).
    /// </summary>
    Task<bool> PostAsync(Uri address, CancellationToken cancellationToken);
}

/// <summary>The default <see cref="IUnsubscribePoster"/>: it follows the rules of <see cref="ExternalImagesOptions"/> (public addresses, ports, timeout).</summary>
public sealed class UnsubscribePoster : IUnsubscribePoster, IDisposable
{
    private readonly ExternalImagesOptions options;
    private readonly HttpClient client;

    public UnsubscribePoster(IOptions<ExternalImagesOptions> options, IDnsResolver dns, Func<IPAddress, bool>? allowedAddress = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Value;
        Func<IPAddress, bool> allowed = allowedAddress ?? (this.options.AllowPrivateAddresses ? _ => true : AddressPolicy.IsPublic);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = this.options.RequestTimeout,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            ConnectCallback = (context, token) => GuardedConnect.ConnectAsync(dns, allowed, context, token),
        };
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>For tests: the same rules, a client that is given.</summary>
    internal UnsubscribePoster(IOptions<ExternalImagesOptions> options, HttpClient client)
    {
        this.options = options.Value;
        this.client = client;
    }

    public bool Enabled => options.Enabled;

    public async Task<bool> PostAsync(Uri address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!options.Enabled || !address.IsAbsoluteUri || address.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(address.UserInfo) || !options.AllowedPorts.Contains(address.Port))
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = new StringContent(UnsubscribeHeaders.OneClickBody, System.Text.Encoding.ASCII, new MediaTypeHeaderValue("application/x-www-form-urlencoded")),
            };
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible)");
            request.Headers.Referrer = null;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return false;
        }
    }

    public void Dispose() => client.Dispose();
}
