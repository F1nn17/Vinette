using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vinette.Api.Tests;

/// <summary>
/// Certificate authorities made while the tests run (nothing is kept in the repository). The "own" one is added to the trusted roots of the user for the time of the
/// tests, the "foreign" one is not. Only on Linux, where that needs no confirmation and no rights: elsewhere nothing is added and the tests that need it are skipped.
/// </summary>
public sealed class OwnAuthority : IDisposable
{
    private readonly X509Certificate2 own = CreateAuthority("own");
    private readonly X509Certificate2 foreign = CreateAuthority("foreign");

    public OwnAuthority() => ChangeStore(store => store.Add(X509CertificateLoader.LoadCertificate(own.RawData)));

    /// <summary>A server certificate for <paramref name="names"/>, of the own authority unless said otherwise. Without a <paramref name="crlUrl"/> it names no revocation list.</summary>
    public X509Certificate2 Issue(string[]? names = null, bool expired = false, bool byForeign = false, string? crlUrl = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=mail", key, HashAlgorithmName.SHA256);
        var alternative = new SubjectAlternativeNameBuilder();
        foreach (var name in names ?? ["localhost", "127.0.0.1"])
        {
            if (IPAddress.TryParse(name, out var address))
            {
                alternative.AddIpAddress(address);
            }
            else
            {
                alternative.AddDnsName(name);
            }
        }

        var authority = byForeign ? foreign : own;
        request.CertificateExtensions.Add(alternative.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        if (crlUrl is not null)
        {
            request.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([crlUrl]));
        }

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.Create(authority, now.AddDays(-20), expired ? now.AddDays(-1) : now.AddDays(5), RandomNumberGenerator.GetBytes(8));
        return certificate.CopyWithPrivateKey(key);
    }

    /// <summary>The revocation list of the own authority with <paramref name="revoked"/> on it.</summary>
    public byte[] RevocationList(X509Certificate2 revoked)
    {
        var list = new CertificateRevocationListBuilder();
        list.AddEntry(revoked);
        return list.Build(own, BigInteger.One, DateTimeOffset.UtcNow.AddDays(1), HashAlgorithmName.SHA256);
    }

    public void Dispose()
    {
        ChangeStore(store => store.Remove(X509CertificateLoader.LoadCertificate(own.RawData)));
        own.Dispose();
        foreign.Dispose();
    }

    private static void ChangeStore(Action<X509Store> change)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        change(store);
    }

    private static X509Certificate2 CreateAuthority(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=Vinette test {name} {Guid.NewGuid():N}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(30));
    }
}

/// <summary>Just enough of IMAP, submission and ManageSieve over TLS from the first byte to take any sign-in and any mail.</summary>
public sealed class FakeTlsMailServer : IDisposable
{
    public enum Protocol
    {
        Imap,
        Smtp,
        Sieve,
    }

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly X509Certificate2 certificate;
    private readonly Protocol protocol;

    public FakeTlsMailServer(Protocol protocol, X509Certificate2 certificate)
    {
        this.protocol = protocol;
        this.certificate = certificate;
        listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        certificate.Dispose();
        stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        var token = stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                _ = ServeAsync(await listener.AcceptTcpClientAsync(token), token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using var connection = client;
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            using var reader = new StreamReader(tls, Encoding.Latin1);
            await using var writer = new StreamWriter(tls, Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync(protocol switch { Protocol.Imap => "* OK ready", Protocol.Smtp => "220 ready", _ => "OK" });
            var data = false;
            while (await reader.ReadLineAsync(token) is { } line)
            {
                if (data)
                {
                    data = line != ".";
                    if (!data)
                    {
                        await writer.WriteLineAsync("250 kept");
                    }

                    continue;
                }

                data = protocol == Protocol.Smtp && line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase);
                await writer.WriteLineAsync(Answer(line));
                if (line.EndsWith("LOGOUT", StringComparison.OrdinalIgnoreCase) || line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    break; // a server closes after saying goodbye
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            // A client that does not take the certificate goes away in the middle of the handshake.
        }
    }

    private string Answer(string line)
    {
        if (protocol == Protocol.Sieve)
        {
            return "OK";
        }

        if (protocol == Protocol.Smtp)
        {
            return line.Split(' ')[0].ToUpperInvariant() switch { "DATA" => "354 go on", "QUIT" => "221 bye", _ => "250 ok" };
        }

        var parts = line.Split(' ', 3);
        var untagged = parts[1].ToUpperInvariant() switch
        {
            "CAPABILITY" => "* CAPABILITY IMAP4rev1\r\n",
            "LIST" when line.Contains("INBOX", StringComparison.OrdinalIgnoreCase) => "* LIST () \"/\" INBOX\r\n",
            "LIST" => "* LIST (\\Noselect) \"/\" \"\"\r\n",
            "LOGOUT" => "* BYE\r\n",
            _ => string.Empty,
        };
        return $"{untagged}{parts[0]} OK done";
    }
}

/// <summary>Hands out a revocation list over http, as an authority does.</summary>
public sealed class RevocationListServer : IDisposable
{
    private readonly HttpListener listener = new();
    private volatile byte[] list = [];

    public RevocationListServer()
    {
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/own.crl";
        }

        listener.Prefixes.Add(Url[..(Url.LastIndexOf('/') + 1)]);
        listener.Start();
        _ = ServeAsync();
    }

    public string Url { get; }

    public void Publish(byte[] revocationList) => list = revocationList;

    public void Dispose() => listener.Close();

    private async Task ServeAsync()
    {
        try
        {
            while (listener.IsListening)
            {
                var context = await listener.GetContextAsync();
                context.Response.ContentType = "application/pkix-crl";
                context.Response.Close(list, willBlock: false);
            }
        }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
        {
            // The test is over.
        }
    }
}
