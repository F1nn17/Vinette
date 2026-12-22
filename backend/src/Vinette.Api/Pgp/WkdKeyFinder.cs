using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Core.Telemetry;

namespace Vinette.Api.Pgp;

/// <summary>What a lookup came to.</summary>
public enum WkdStatus
{
    /// <summary>A key was found.</summary>
    Found,

    /// <summary>The domain publishes no key for the address (or what it published is not a key).</summary>
    NotFound,

    /// <summary>The address is not one a key can be looked up for.</summary>
    BadAddress,

    /// <summary>Lookups are switched off (<c>Pgp:Wkd:Enabled</c>).</summary>
    Disabled,
}

/// <summary>The answer of a lookup. <paramref name="Key"/> is the binary OpenPGP key as the domain published it; the browser reads it, shows the fingerprint and asks.</summary>
/// <param name="Status">What came of it.</param>
/// <param name="Key">The key (only when <see cref="WkdStatus.Found"/>).</param>
/// <param name="Method"><c>advanced</c> (<c>openpgpkey.</c> sub-domain) or <c>direct</c>.</param>
public sealed record WkdResult(WkdStatus Status, byte[]? Key = null, string? Method = null);

/// <summary>Finds the public OpenPGP key of an address by Web Key Directory (draft-koch-openpgp-webkey-service).</summary>
public interface IWkdKeyFinder
{
    /// <summary>Whether lookups are switched on.</summary>
    bool Enabled { get; }

    Task<WkdResult> FindAsync(string address, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="IWkdKeyFinder"/> (VIN-269). The request is made by the server: https only (port 443), a public address (the name is resolved once and the
/// address checked at the connection: SSRF, DNS rebinding), no redirects, no cookies, a time limit, a size limit, and nothing but a plausible OpenPGP key is passed on.
/// The result is remembered for a while under a hash of the address, so the address is not kept in memory in clear either. Nothing here writes an address or a key to a log.
/// </summary>
public sealed class WkdKeyFinder : IWkdKeyFinder, IDisposable
{
    private const string ZBase32 = "ybndrfg8ejkmcpqxot1uwisza345h769";

    private readonly WkdOptions options;
    private readonly HttpClient client;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 16 * 1024 }); // in KB: at most about 16 MB of keys

    public WkdKeyFinder(IOptions<WkdOptions> options, IOptions<ExternalImagesOptions> images, IDnsResolver dns)
        : this(options, CreateClient(options.Value, dns, images.Value.AllowPrivateAddresses ? _ => true : AddressPolicy.IsPublic))
    {
    }

    /// <summary>For tests: the same rules, a client that is given.</summary>
    internal WkdKeyFinder(IOptions<WkdOptions> options, HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.Value;
        this.client = client;
    }

    public bool Enabled => options.Enabled;

    public async Task<WkdResult> FindAsync(string address, CancellationToken cancellationToken)
    {
        if (!options.Enabled)
        {
            return new WkdResult(WkdStatus.Disabled);
        }

        if (!TryParse(address, out var local, out var domain))
        {
            return new WkdResult(WkdStatus.BadAddress);
        }

        var cacheKey = "wkd:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(local + "@" + domain)));
        if (cache.TryGetValue(cacheKey, out WkdResult? cached) && cached is not null)
        {
            return cached;
        }

        var hash = HashOf(local);
        var query = "?l=" + Uri.EscapeDataString(local);
        var candidates = new[]
        {
            ("advanced", new Uri($"https://openpgpkey.{domain}/.well-known/openpgpkey/{domain}/hu/{hash}{query}")),
            ("direct", new Uri($"https://{domain}/.well-known/openpgpkey/hu/{hash}{query}")),
        };

        WkdResult result = new(WkdStatus.NotFound);
        foreach (var (method, url) in candidates)
        {
            var key = await FetchAsync(url, cancellationToken).ConfigureAwait(false);
            if (key is not null)
            {
                result = new WkdResult(WkdStatus.Found, key, method);
                break;
            }
        }

        var ttl = result.Status == WkdStatus.Found ? options.CacheTtl : options.NegativeCacheTtl;
        if (ttl > TimeSpan.Zero)
        {
            _ = cache.Set(cacheKey, result, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl, Size = 1 + (result.Key?.Length ?? 0) / 1024 });
        }

        return result;
    }

    /// <summary>The name of a key file: the z-base-32 of the SHA-1 of the local part in lower case (the draft's own choice; SHA-1 is only a file name here).</summary>
    internal static string HashOf(string local)
    {
#pragma warning disable CA5350 // the Web Key Directory names key files by the SHA-1 of the local part; nothing is protected by it
        var digest = SHA1.HashData(Encoding.UTF8.GetBytes(local.ToLowerInvariant()));
#pragma warning restore CA5350
        var builder = new StringBuilder(32);
        int buffer = 0, bits = 0;
        foreach (var b in digest)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                builder.Append(ZBase32[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            builder.Append(ZBase32[(buffer << (5 - bits)) & 31]);
        }

        return builder.ToString();
    }

    /// <summary>Splits an address into the local part and an ASCII domain; refuses what is not a plain name on the internet (a literal address, a single label, odd characters).</summary>
    internal static bool TryParse(string? address, out string local, out string domain)
    {
        local = domain = string.Empty;
        if (string.IsNullOrWhiteSpace(address) || address.Length > 254)
        {
            return false;
        }

        var at = address.LastIndexOf('@');
        if (at < 1 || at == address.Length - 1)
        {
            return false;
        }

        var localPart = address[..at].Trim();
        var domainPart = address[(at + 1)..].Trim().TrimEnd('.');
        if (localPart.Length is 0 or > 64 || localPart.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '\\' or '@'))
        {
            return false;
        }

        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(domainPart).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        var labels = ascii.Split('.');
        if (labels.Length < 2 || ascii.Length > 253 || IPAddress.TryParse(ascii, out _) || labels.Any(l => l.Length is 0 or > 63 || l[0] == '-' || l[^1] == '-' || !l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) || labels[^1].All(char.IsAsciiDigit))
        {
            return false;
        }

        local = localPart.ToLowerInvariant();
        domain = ascii;
        return true;
    }

    /// <summary>Whether the bytes begin like an OpenPGP public key: a packet header whose tag is 6 (a public key packet), old or new format.</summary>
    internal static bool LooksLikePublicKey(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 40)
        {
            return false;
        }

        var first = bytes[0];
        if ((first & 0x80) == 0)
        {
            return false;
        }

        var tag = (first & 0x40) != 0 ? first & 0x3F : (first & 0x3C) >> 2;
        return tag == 6;
    }

    public void Dispose()
    {
        client.Dispose();
        cache.Dispose();
    }

    private async Task<byte[]?> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.RequestTimeout);
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Wkd, "fetch");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = null;
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible)");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            call.Finish(ExternalCalls.Outcomes.Ok); // the server answered; "no key here" is an ordinary answer
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > options.MaxKeyBytes)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > options.MaxKeyBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            return LooksLikePublicKey(bytes) ? bytes : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                call.Finish(ExternalCalls.Outcomes.Cancelled);
                throw;
            }

            if (exception is OperationCanceledException)
            {
                call.Finish(ExternalCalls.Outcomes.Timeout);
            }

            return null;
        }
    }

    private static HttpClient CreateClient(WkdOptions options, IDnsResolver dns, Func<IPAddress, bool> allowed)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.RequestTimeout,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            ConnectCallback = (context, token) => GuardedConnect.ConnectAsync(dns, allowed, context, token),
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 4 * 1024 * 1024 };
    }
}
