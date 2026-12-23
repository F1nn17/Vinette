using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>Whether a write reached a replica.</summary>
public enum Confirmation
{
    /// <summary>No replica is configured or was ever seen.</summary>
    NotRequired,

    Confirmed,

    /// <summary>Not enough replicas answered in time.</summary>
    TimedOut,

    /// <summary>The primary that answered is not the one the write was made on.</summary>
    PrimaryChanged,

    /// <summary>Redis could not be asked, or does not allow <c>WAIT</c>.</summary>
    Failed,
}

/// <summary>Waits until the writes made so far are on a replica.</summary>
public interface IReplicaBarrier
{
    /// <param name="primaryBefore">The <c>run_id</c> of the primary before the write, if known.</param>
    Task<Confirmation> ConfirmAsync(string? primaryBefore, CancellationToken cancellationToken);
}

/// <summary>What the process knows about the primary of Redis: which server it is (<c>run_id</c>) and whether it ever had a replica.</summary>
public sealed class RedisPrimaryState
{
    private const string Script = "return redis.call('INFO', 'server') .. redis.call('INFO', 'replication')";

    private volatile string? runId;
    private volatile bool seenReplica;

    public string? RunId => runId;

    public bool SeenReplica => seenReplica;

    public void Observe(string? id, long connectedReplicas)
    {
        runId = id ?? runId;
        if (connectedReplicas > 0)
        {
            seenReplica = true;
        }
    }

    /// <summary>Asks the primary; throws what StackExchange.Redis throws when it cannot.</summary>
    public async Task ProbeAsync(IConnectionMultiplexer redis, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(redis);
        var info = (string?)await redis.GetDatabase().ScriptEvaluateAsync(Script, flags: CommandFlags.DemandMaster).WaitAsync(cancellationToken).ConfigureAwait(false);
        Observe(Field(info, "run_id:"), long.TryParse(Field(info, "connected_slaves:"), out var count) ? count : 0);
    }

    internal static string? Field(string? info, string name) =>
        info?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(name, StringComparison.Ordinal))?[name.Length..];
}

/// <summary>
/// <c>WAIT</c> after a write that narrows access (VIN-341, ADR-0032). <c>WAIT</c> blocks its connection, and it covers only the writes of that connection, so it has a connection of its own:
/// there a small write is made and then waited for. The replication stream is one and ordered, so a replica that has this write has every write the primary made before it.
/// One wait runs at a time; who arrives meanwhile shares the next one, so a replica that is away delays an answer by at most two timeouts and never queues up.
/// </summary>
public sealed class RedisReplicaBarrier(IOptions<RedisOptions> options, RedisPrimaryState primary) : IReplicaBarrier, IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly Lazy<Task<ConnectionMultiplexer>> connection = new(() => Task.Run(() => SessionServices.ConnectRedis(options.Value)));
    private TaskCompletionSource<(Confirmation Answer, string? RunId)>? next;
    private bool running;

    /// <summary>How many replicas a write waits for: the setting, or one when the connection names Sentinel or a replica was ever seen.</summary>
    public int Required =>
        options.Value.SecurityWriteReplicas
        ?? (primary.SeenReplica || !string.IsNullOrEmpty(ConfigurationOptions.Parse(options.Value.ConnectionString!).ServiceName) ? 1 : 0);

    public async Task<Confirmation> ConfirmAsync(string? primaryBefore, CancellationToken cancellationToken)
    {
        if (Required == 0)
        {
            return Confirmation.NotRequired;
        }

        TaskCompletionSource<(Confirmation Answer, string? RunId)> mine;
        lock (gate)
        {
            mine = next ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!running)
            {
                running = true;
                _ = Task.Run(PumpAsync, CancellationToken.None);
            }
        }

        var (answer, runId) = await mine.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return answer == Confirmation.Confirmed && primaryBefore is not null && runId is not null && !string.Equals(primaryBefore, runId, StringComparison.Ordinal)
            ? Confirmation.PrimaryChanged
            : answer;
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            TaskCompletionSource<(Confirmation Answer, string? RunId)> round;
            lock (gate)
            {
                if (next is null)
                {
                    running = false;
                    return;
                }

                round = next;
                next = null;
            }

            try
            {
                round.SetResult(await WaitOnceAsync().ConfigureAwait(false));
            }
            catch (Exception) // whatever it was, those who wait must get an answer: "not confirmed"
            {
                round.SetResult((Confirmation.Failed, null));
            }
        }
    }

    private async Task<(Confirmation Answer, string? RunId)> WaitOnceAsync()
    {
        var required = Required;
        var redis = await connection.Value.ConfigureAwait(false);
        var batch = redis.GetDatabase().CreateBatch();
        var write = batch.StringSetAsync(options.Value.KeyPrefix + "journal:barrier", Guid.NewGuid().ToString("N"), TimeSpan.FromHours(1), When.Always, CommandFlags.DemandMaster);
        var wait = batch.ExecuteAsync("WAIT", [required, (long)options.Value.SecurityWriteTimeout.TotalMilliseconds], CommandFlags.DemandMaster);
        var server = batch.ScriptEvaluateAsync("return redis.call('INFO', 'server')", flags: CommandFlags.DemandMaster);
        batch.Execute();
        _ = await write.ConfigureAwait(false);
        var acknowledged = (long)await wait.ConfigureAwait(false);
        var runId = RedisPrimaryState.Field((string?)await server.ConfigureAwait(false), "run_id:");
        return (acknowledged >= required ? Confirmation.Confirmed : Confirmation.TimedOut, runId);
    }

    public async ValueTask DisposeAsync()
    {
        if (connection.IsValueCreated)
        {
            await (await connection.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }
    }
}
