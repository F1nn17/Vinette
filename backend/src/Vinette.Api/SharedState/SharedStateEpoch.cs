using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Api.Settings;
using Vinette.Api.Storage;

namespace Vinette.Api.SharedState;

/// <summary>The security state in Redis was lost or replaced: nobody signs in until an administrator accepts that (VIN-313, ADR-0032).</summary>
public sealed class SharedStateResetException : Exception
{
    public SharedStateResetException()
        : base("The shared state was reset.")
    {
    }

    public SharedStateResetException(string message)
        : base(message)
    {
    }

    public SharedStateResetException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The marker of the "epoch" of the security state in Redis (VIN-313, ADR-0032): a random id in <c>{prefix}epoch</c> (no expiry) and a copy of it in <c>shared-epoch</c> in the settings
/// directory, which is on the persistent volume. A second step of sign-in, a binding of a mailbox to a person, a used recovery code that Redis has lost reads as "there is none"; the marker
/// is lost with them, so the copy on the volume tells the difference between "nothing was ever set" and "it is gone".
/// <para>
/// It is used only when a document store is in Redis (second step, bindings of single sign-on, keys for scripts, the queue of scheduled messages). Both places empty: a first start, the
/// marker is made. Only the file empty (a new instance or a new volume): the marker of Redis is copied. The file holds an id that Redis does not: a reset, and nothing but
/// <see cref="AcceptAsync"/> ends it. Every question reads both again, so there is no cache to go stale.
/// </para>
/// </summary>
public sealed partial class SharedStateEpoch(IServiceProvider services, ILogger<SharedStateEpoch> logger)
{
    /// <summary>The name of the file with the copy of the marker, in the settings directory.</summary>
    public const string FileName = "shared-epoch";

    private const string KeyName = "epoch";

    private volatile bool reset;

    /// <summary>Whether any security state is kept in Redis, so that there is something to watch.</summary>
    public bool Active =>
        Options<TwoFactorOptions>().Store == DocumentStoreKind.Redis
        || Options<AuthOptions>().Oidc.Store == DocumentStoreKind.Redis
        || Options<AppTokensOptions>().Store == DocumentStoreKind.Redis
        || Options<SchedulingOptions>().Store == DocumentStoreKind.Redis;

    /// <summary>What the last question found.</summary>
    public bool WasReset => reset;

    private IDatabase Database => services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    private string Key => Options<RedisOptions>().KeyPrefix + KeyName;

    private string FilePath => Path.Combine(FileUserSettingsStore.ResolveDirectory(Options<SettingsOptions>().Path), FileName);

    /// <summary>
    /// Compares the two copies, making or copying the marker where that is right, and says whether the state was reset. <see cref="SharedStateUnavailableException"/> when Redis or the file
    /// cannot be asked: the caller refuses, it does not guess.
    /// </summary>
    public async Task<bool> IsResetAsync(CancellationToken cancellationToken)
    {
        if (!Active)
        {
            return false;
        }

        // The file first: a marker is always written to Redis before the file, so a file that is there is never ahead of Redis.
        var stored = await ReadFileAsync(cancellationToken).ConfigureAwait(false);
        var shared = await ReadRedisAsync(cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            if (shared is null)
            {
                _ = await WriteRedisAsync(NewId(), When.NotExists).ConfigureAwait(false);
                shared = await ReadRedisAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new SharedStateUnavailableException("The marker of the shared state could not be written.");
            }

            await WriteFileAsync(shared, cancellationToken).ConfigureAwait(false);
            stored = shared;
        }

        reset = !string.Equals(stored, shared, StringComparison.Ordinal);
        AppMetrics.SharedStateEpoch(reset);
        return reset;
    }

    /// <summary>Refuses (<see cref="SharedStateResetException"/>) when the state was reset. Call it <b>after</b> reading a document that decides about access: data lost before that read took the marker with it.</summary>
    public async Task EnsureIntactAsync(CancellationToken cancellationToken)
    {
        if (await IsResetAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new SharedStateResetException();
        }
    }

    /// <summary>The administrator's decision: what is in Redis now is the state from here on. False when there was nothing to accept.</summary>
    public async Task<bool> AcceptAsync(CancellationToken cancellationToken)
    {
        if (!await IsResetAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var id = NewId();
        _ = await WriteRedisAsync(id, When.Always).ConfigureAwait(false);
        await WriteFileAsync(id, cancellationToken).ConfigureAwait(false);
        reset = false;
        AppMetrics.SharedStateEpoch(false);
        return true;
    }

    /// <summary>How many mailboxes have a second-step document in Redis; none when the second step is not kept there.</summary>
    public async Task<long?> SecondStepDocumentsAsync(CancellationToken cancellationToken)
    {
        if (Options<TwoFactorOptions>().Store != DocumentStoreKind.Redis)
        {
            return null;
        }

        var ids = await services.GetRequiredService<RedisCasDocuments>().IdsAsync(TwoFactor.RedisTwoFactorStore.Kind, cancellationToken).ConfigureAwait(false);
        return ids.Count;
    }

    /// <summary>
    /// What Redis says about its append-only file: true or false, or null when it cannot be asked (a provider that forbids <c>INFO</c>, Redis away).
    /// </summary>
    public async Task<bool?> AppendOnlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            // By a script: the client keeps INFO for a connection in admin mode, which the application does not ask for.
            var info = (string?)await Database.ScriptEvaluateAsync("return redis.call('INFO', 'persistence')", flags: CommandFlags.DemandMaster).WaitAsync(cancellationToken).ConfigureAwait(false);
            var line = info?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("aof_enabled:", StringComparison.Ordinal));
            return line switch { "aof_enabled:1" => true, "aof_enabled:0" => false, _ => null };
        }
        catch (Exception exception) when (RedisGuard.IsFailure(exception))
        {
            var reason = exception.GetType().Name;
            LogInfoFailed(logger, reason);
            return null;
        }
    }

    private T Options<T>()
        where T : class => services.GetRequiredService<IOptions<T>>().Value;

    private static string NewId() => Guid.NewGuid().ToString("N");

    private async Task<string?> ReadRedisAsync(CancellationToken cancellationToken) =>
        await RedisGuard.RunAsync(async () => (string?)await Database.StringGetAsync(Key, CommandFlags.DemandMaster).WaitAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    private async Task<bool> WriteRedisAsync(string id, When when) =>
        await RedisGuard.RunAsync(() => Database.StringSetAsync(Key, id, expiry: null, when: when, flags: CommandFlags.DemandMaster)).ConfigureAwait(false);

    private async Task<string?> ReadFileAsync(CancellationToken cancellationToken)
    {
        try
        {
            // A file that is there but holds something else (empty, cut short) stays what it is: it matches no marker, and that closes the sign-in.
            return File.Exists(FilePath) ? (await File.ReadAllTextAsync(FilePath, cancellationToken).ConfigureAwait(false)).Trim() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SharedStateUnavailableException("The marker file of the shared state cannot be read.", exception);
        }
    }

    private async Task WriteFileAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            await FileDocuments.WriteAtomicAsync(FilePath, System.Text.Encoding.ASCII.GetBytes(id), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new SharedStateUnavailableException("The marker file of the shared state cannot be written.", exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Redis did not answer INFO persistence ({Reason})")]
    private static partial void LogInfoFailed(ILogger logger, string reason);
}

/// <summary>
/// At start: says whether Redis keeps an append-only file (without one a restart loses the security state; with <c>Hardening:Enabled</c> that stops the start) and looks at the marker.
/// Then every minute: the marker again, a Critical message for as long as it does not match, and the number of second-step documents.
/// </summary>
internal sealed partial class SharedStateEpochMonitor(SharedStateEpoch epoch, IOptions<HardeningOptions> hardening, TimeProvider time, ILogger<SharedStateEpochMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (epoch.Active)
        {
            switch (await epoch.AppendOnlyAsync(cancellationToken).ConfigureAwait(false))
            {
                case false when hardening.Value.Enabled:
                    throw new InvalidOperationException("Hardening:Enabled needs Redis with an append-only file (appendonly yes): the second step of sign-in and other security state are kept there (docs/admin-guide.md, ADR-0032).");
                case false:
                    LogNoAppendOnlyFile(logger);
                    break;
                case null:
                    LogPersistenceUnknown(logger);
                    break;
            }

            await LookAsync(cancellationToken).ConfigureAwait(false);
        }

        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!epoch.Active)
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
            if (await epoch.IsResetAsync(cancellationToken).ConfigureAwait(false))
            {
                LogReset(logger);
            }

            if (await epoch.SecondStepDocumentsAsync(cancellationToken).ConfigureAwait(false) is { } count)
            {
                AppMetrics.SecondStepDocuments(count);
            }
        }
        catch (SharedStateUnavailableException exception)
        {
            LogNotChecked(logger, exception.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "The security state in Redis was lost or replaced (shared_state_reset): nobody can sign in. Restore Redis, or accept the loss with: dotnet Vinette.Api.dll admin accept-shared-state-reset (docs/disaster-recovery.md)")]
    private static partial void LogReset(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Redis keeps no append-only file (aof_enabled:0): a restart of Redis loses the second step of sign-in and other security state, and the sign-in closes until an administrator accepts the loss (docs/admin-guide.md, ADR-0032)")]
    private static partial void LogNoAppendOnlyFile(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check whether Redis keeps an append-only file (INFO persistence did not answer): check appendonly yes yourself")]
    private static partial void LogPersistenceUnknown(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The marker of the shared state could not be checked now: {Reason}")]
    private static partial void LogNotChecked(ILogger logger, string reason);
}

/// <summary>Not ready while the state is reset. Redis that cannot be asked is the other check's business: what was found last stands.</summary>
internal sealed class SharedStateEpochReadinessCheck(SharedStateEpoch epoch) : IReadinessCheck
{
    public string? Reason => Errors.ErrorCodes.SharedStateReset;

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return !await epoch.IsResetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SharedStateUnavailableException)
        {
            return !epoch.WasReset;
        }
    }
}
