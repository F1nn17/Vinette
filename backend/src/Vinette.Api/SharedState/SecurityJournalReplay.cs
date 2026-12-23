using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;

namespace Vinette.Api.SharedState;

/// <summary>What replaying one record did.</summary>
public enum ReplayOutcome
{
    /// <summary>It was already so.</summary>
    Unchanged,

    Applied,

    /// <summary>Applying it would have left a mailbox without a second step, so it was not applied.</summary>
    HeldBack,
}

/// <summary>A store that can take away again what a record names. Replaying journals nothing.</summary>
public interface ISecurityReplay
{
    bool Covers(string op);

    Task<ReplayOutcome> ReplayAsync(SecurityRecord record, CancellationToken cancellationToken);
}

/// <summary>For a store that keeps nothing in Redis.</summary>
public sealed class NoSecurityReplay : ISecurityReplay
{
    public static NoSecurityReplay Instance { get; } = new();

    public bool Covers(string op) => false;

    public Task<ReplayOutcome> ReplayAsync(SecurityRecord record, CancellationToken cancellationToken) => Task.FromResult(ReplayOutcome.Unchanged);
}

public sealed record ReplayResult(int Applied, int HeldBack, int Failed);

/// <summary>Takes away again everything the journal of the last <c>Redis:SecurityJournalRetention</c> names. Safe to run any number of times and on several instances at once.</summary>
public sealed partial class SecurityJournalReplay(
    SecurityJournalFile file,
    IEnumerable<ISecurityReplay> stores,
    IOptions<RedisOptions> options,
    TimeProvider time,
    IAuditLog audit,
    ILogger<SecurityJournalReplay> logger)
{
    /// <summary><see cref="SharedStateUnavailableException"/> when Redis cannot be asked: run it again later. A record that fails for another reason is counted and the rest goes on.</summary>
    public async Task<ReplayResult> ReplayAsync(CancellationToken cancellationToken)
    {
        var since = time.GetUtcNow() - options.Value.SecurityJournalRetention;
        IReadOnlyList<SecurityRecord> records;
        try
        {
            file.Prune(since);
            records = file.Read(since);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppMetrics.SecurityJournalError("replay");
            LogNotRead(logger, exception.GetType().Name);
            return new ReplayResult(0, 0, 1);
        }

        var all = stores.ToList();
        int applied = 0, held = 0, failed = 0;
        foreach (var record in records)
        {
            if (all.FirstOrDefault(s => s.Covers(record.Op)) is not { } store)
            {
                continue;
            }

            try
            {
                switch (await store.ReplayAsync(record, cancellationToken).ConfigureAwait(false))
                {
                    case ReplayOutcome.Applied:
                        applied++;
                        AppMetrics.SecurityJournalReplayed(record.Op);
                        break;
                    case ReplayOutcome.HeldBack:
                        held++;
                        break;
                }
            }
            catch (Exception exception) when (RedisGuard.IsFailure(exception))
            {
                throw new SharedStateUnavailableException(RedisGuard.Unreachable, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not SharedStateUnavailableException)
            {
                // Anything else is about this one document (damaged, written by a newer version): it must not stop the other records, nor the application.
                if (exception.InnerException is SharedStateUnavailableException away)
                {
                    throw away;
                }

                failed++;
                AppMetrics.SecurityJournalError("replay");
                LogRecordFailed(logger, record.Op, exception.GetType().Name);
            }
        }

        if (applied > 0 || held > 0 || failed > 0)
        {
            audit.Record(new AuditEvent("security.replay", failed > 0 ? "failed" : held > 0 ? "held_back" : "succeeded", null, null, new Dictionary<string, string>
            {
                ["applied"] = applied.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["heldBack"] = held.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["failed"] = failed.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
        }

        return new ReplayResult(applied, held, failed);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The security journal could not be read ({Reason})")]
    private static partial void LogNotRead(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "A record of the security journal ({Operation}) could not be replayed ({Reason})")]
    private static partial void LogRecordFailed(ILogger logger, string operation, string reason);
}

/// <summary>
/// Replays the journal at start, and again whenever the primary of Redis is another server than the one last replayed into (a failover, a restart) or the connection came back. It looks
/// every second, so what was lost is taken away again about a second after the application reaches the new primary.
/// </summary>
internal sealed partial class SecurityJournalMonitor(
    RedisPrimaryState primary,
    IServiceProvider services,
    TimeProvider time,
    ILogger<SecurityJournalMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private SecurityJournalReplay? replay; // made only where the journal is used: it brings the stores with it
    private bool done;
    private string? replayedInto;
    private volatile bool dirty;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (SecurityJournalServices.Active(services))
        {
            replay = services.GetRequiredService<SecurityJournalReplay>();
            AppMetrics.SecurityJournalStarted();
            var redis = services.GetRequiredService<IConnectionMultiplexer>();
            redis.ConnectionRestored += (_, _) => dirty = true;
            await LookAsync(cancellationToken).ConfigureAwait(false);
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (replay is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await LookAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task LookAsync(CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                await primary.ProbeAsync(services.GetRequiredService<IConnectionMultiplexer>(), cancellationToken).ConfigureAwait(false);
            }
            catch (RedisServerException exception)
            {
                var reason = exception.GetType().Name;
                LogNoInfo(logger, reason); // INFO forbidden: the start and a reconnect are all there is to go by
            }

            var server = primary.RunId;
            if (done && !dirty && string.Equals(server, replayedInto, StringComparison.Ordinal))
            {
                return;
            }

            dirty = false;
            var result = await replay!.ReplayAsync(cancellationToken).ConfigureAwait(false);
            replayedInto = server;
            done = true;
            if (result.Applied > 0 || result.HeldBack > 0)
            {
                LogReplayed(logger, result.Applied, result.HeldBack);
            }
        }
        catch (Exception exception) when (RedisGuard.IsFailure(exception) || exception is SharedStateUnavailableException)
        {
            dirty = true; // try again at the next look
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The security journal was replayed: {Applied} narrowings had been lost and were applied again, {HeldBack} held back")]
    private static partial void LogReplayed(ILogger logger, int applied, int heldBack);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Redis did not answer INFO ({Reason})")]
    private static partial void LogNoInfo(ILogger logger, string reason);
}
