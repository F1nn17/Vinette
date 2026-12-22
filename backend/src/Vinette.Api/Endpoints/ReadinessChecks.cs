using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;

namespace Vinette.Api.Endpoints;

/// <summary>One thing the application needs to take requests (VIN-163): the answer of <c>/api/v1/health/ready</c> is "ready" only if every check is.</summary>
public interface IReadinessCheck
{
    /// <summary>True if this part works. Never throws: a part that cannot be asked is not working.</summary>
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);

    /// <summary>A fixed code that the answer names when this check fails; none for the checks that name no cause.</summary>
    string? Reason => null;
}

/// <summary>The session store (Redis) answers. Without it every request that carries a session fails, though the process is alive.</summary>
public sealed class RedisReadinessCheck(IConnectionMultiplexer redis) : IReadinessCheck
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Limit);
            _ = await redis.GetDatabase().PingAsync().WaitAsync(limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested(); // the caller went away: not a verdict on Redis
            return false;
        }
    }
}

/// <summary>The data directories can be written to (the volume is mounted and not full or read-only).</summary>
public sealed class DataDirectoriesReadinessCheck(
    IOptions<KeyStorageOptions> keys,
    IOptions<SettingsOptions> settings,
    IOptions<AttachmentsOptions> attachments,
    IOptions<SchedulingOptions> scheduling) : IReadinessCheck
{
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            DataDirectories.EnsureWritable(
                DataDirectories.Configured(keys.Value, settings.Value, attachments.Value, scheduling.Value)
                    .Concat(DataDirectories.Temporary(Environment.GetEnvironmentVariable("TMPDIR"))));
            return Task.FromResult(true);
        }
        catch (DataDirectories.DataDirectoryException)
        {
            return Task.FromResult(false);
        }
    }
}
