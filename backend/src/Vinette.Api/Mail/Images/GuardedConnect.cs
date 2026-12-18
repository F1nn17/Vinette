using System.Net;
using System.Net.Sockets;

namespace Vinette.Api.Mail.Images;

/// <summary>
/// The one way the application opens a connection on behalf of a message's content (a picture, an unsubscribe): the name is resolved once here
/// and only an address that passes the policy is connected to, so that a name which points inside the network (SSRF, DNS rebinding) leads nowhere.
/// </summary>
internal static class GuardedConnect
{
    /// <summary>Resolves the name once and connects to an address that passed the policy; there is no other way out.</summary>
    public static async ValueTask<Stream> ConnectAsync(IDnsResolver dns, Func<IPAddress, bool> allowed, SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await dns.ResolveAsync(host, cancellationToken).ConfigureAwait(false);

        var candidates = addresses.Where(allowed).ToList();
        if (candidates.Count == 0)
        {
            throw new HttpRequestException("The address is not one that the application connects to for a message.");
        }

        SocketException? last = null;
        foreach (var address in candidates)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("The server could not be reached.", last);
    }
}
