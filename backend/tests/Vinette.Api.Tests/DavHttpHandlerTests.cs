using System.Net;
using System.Net.Sockets;
using System.Text;
using Vinette.Api.Configuration;

namespace Vinette.Api.Tests;

/// <summary>A server that closes the connection after each answer (Radicale) must not lose a change sent right after (VIN-271).</summary>
public sealed class DavHttpHandlerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void No_Connection_Is_Reused_And_Nothing_Is_Followed_Or_Proxied()
    {
        using var handler = DavHttpHandler.Create();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Equal(TimeSpan.FromMilliseconds(1), handler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.Zero, handler.PooledConnectionIdleTimeout);
    }

    [Fact]
    public async Task Changes_Sent_One_After_Another_To_A_Server_That_Closes_Every_Connection_All_Arrive() => await RunAsync();

    private static async Task RunAsync()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var served = 0;
        var server = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var read = 0;
                    while (!Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal) && read < buffer.Length)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(read), stop.Token);
                        if (n == 0) break;
                        read += n;
                    }

                    await Task.Delay(5, stop.Token);
                    // Counted before the answer goes out: the client may read the last answer and the test may count before a later line of the server ran.
                    _ = Interlocked.Increment(ref served);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n"), stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                // the test has stopped the server: a listener that is stopped refuses the next accept
            }
        }, Token);

        using var handler = DavHttpHandler.Create();
        using var http = new HttpClient(handler);
        for (var i = 0; i < 12; i++)
        {
            using var response = await http.PutAsync(new Uri($"http://127.0.0.1:{port}/book/{i}.vcf"), new StringContent("x"), Token);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        Assert.Equal(12, served);
        await stop.CancelAsync();
        listener.Stop();
        await server;
    }
}
