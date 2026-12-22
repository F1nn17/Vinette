using System.Net;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Vinette.TestSupport;

/// <summary>
/// A real Redis Sentinel set-up for failover tests: a master, a replica and three sentinels (quorum 2), all in one container on 127.0.0.1.
/// Every port is published under the same number inside and outside, so the address a sentinel reports for the master is right for the test too
/// (on Windows, Linux and in CI alike). <see cref="KillMasterAsync"/> shuts the current master down; the sentinels promote the replica.
/// </summary>
public sealed class RedisSentinelCluster : IAsyncDisposable
{
    public const string ServiceName = "vinette";

    private int FirstMasterPort { get; init; }

    private int ReplicaPort { get; init; }

    private readonly IContainer container;
    private readonly int[] sentinelPorts;

    private RedisSentinelCluster(IContainer container, int[] sentinelPorts)
    {
        this.container = container;
        this.sentinelPorts = sentinelPorts;
    }

    /// <summary>The connection string the application is given: the sentinels and the name of the master they watch.</summary>
    public string ConnectionString => string.Join(',', sentinelPorts.Select(port => $"127.0.0.1:{port}")) + $",serviceName={ServiceName},connectTimeout=2000,syncTimeout=2000,asyncTimeout=2000";

    public static async Task<RedisSentinelCluster> StartAsync(CancellationToken cancellationToken)
    {
        var ports = FreePorts(5);
        var master = ports[0];
        var replica = ports[1];
        var sentinels = ports[2..];
        var script = string.Join('\n',
        [
            $"redis-server --port {master} --bind 0.0.0.0 --protected-mode no --save '' --appendonly no --daemonize yes --logfile /tmp/master.log",
            $"redis-server --port {replica} --bind 0.0.0.0 --protected-mode no --save '' --appendonly no --daemonize yes --logfile /tmp/replica.log --replicaof 127.0.0.1 {master}",
            .. sentinels.Select(port =>
                $"printf 'port {port}\\nbind 0.0.0.0\\nprotected-mode no\\nsentinel monitor {ServiceName} 127.0.0.1 {master} 2\\n" +
                $"sentinel down-after-milliseconds {ServiceName} 1000\\nsentinel failover-timeout {ServiceName} 5000\\nsentinel parallel-syncs {ServiceName} 1\\n' > /tmp/s{port}.conf; " +
                $"redis-sentinel /tmp/s{port}.conf --daemonize yes --logfile /tmp/s{port}.log"),
            "tail -f /dev/null",
        ]);

        var builder = new ContainerBuilder(RedisFixture.Image).WithEntrypoint("sh", "-c").WithCommand(script);
        foreach (var port in ports)
        {
            builder = builder.WithPortBinding(port, port);
        }

        var container = builder.Build();
        await container.StartAsync(cancellationToken);
        var cluster = new RedisSentinelCluster(container, sentinels) { FirstMasterPort = master, ReplicaPort = replica };
        try
        {
            await UntilAsync(async () => await cluster.ReplicaIsSyncedAsync(cancellationToken), TimeSpan.FromSeconds(60), "the sentinels did not see a master with a replica", cancellationToken);
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    /// <summary>The port of the master the sentinels hold now.</summary>
    public async Task<int> MasterPortAsync(CancellationToken cancellationToken)
    {
        var lines = (await RunAsync(sentinelPorts[0], ["sentinel", "get-master-addr-by-name", ServiceName], cancellationToken)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length >= 2 ? int.Parse(lines[1], System.Globalization.CultureInfo.InvariantCulture) : throw new InvalidOperationException("no master");
    }

    /// <summary>Shuts the master down without saving, as a crashed node would be gone.</summary>
    public async Task KillMasterAsync(CancellationToken cancellationToken)
    {
        var port = await MasterPortAsync(cancellationToken);
        _ = await container.ExecAsync(["redis-cli", "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "shutdown", "nosave"], cancellationToken);
    }

    /// <summary>Cuts the replica off from the master (it keeps what it has): the writes that follow exist on the master only.</summary>
    public async Task DetachReplicaAsync(CancellationToken cancellationToken)
    {
        var master = await MasterPortAsync(cancellationToken);
        // The replica points at a port nobody listens on; a sentinel would point it back only after several seconds of this.
        var replica = master == ReplicaPort ? FirstMasterPort : ReplicaPort;
        _ = await RunAsync(replica, ["replicaof", "127.0.0.1", "1"], cancellationToken);
    }

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    private async Task<bool> ReplicaIsSyncedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var info = await RunAsync(sentinelPorts[0], ["sentinel", "master", ServiceName], cancellationToken);
            return info.Contains("num-slaves", StringComparison.Ordinal) && info.Contains("num-slaves\n1\n", StringComparison.Ordinal) && info.Contains("num-other-sentinels\n2\n", StringComparison.Ordinal);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async Task<string> RunAsync(int port, string[] arguments, CancellationToken cancellationToken)
    {
        var result = await container.ExecAsync(["redis-cli", "-p", port.ToString(System.Globalization.CultureInfo.InvariantCulture), .. arguments], cancellationToken);
        return result.ExitCode == 0 ? result.Stdout.Replace("\r", string.Empty, StringComparison.Ordinal) : throw new InvalidOperationException(result.Stderr);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan limit, string failure, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            while (!await condition())
            {
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(failure);
        }
    }

    private static int[] FreePorts(int count)
    {
        var listeners = Enumerable.Range(0, count).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
        try
        {
            foreach (var listener in listeners)
            {
                listener.Start();
            }

            return [.. listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port)];
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }
    }
}
