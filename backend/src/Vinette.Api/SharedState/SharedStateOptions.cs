using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.SharedState;

/// <summary>Where the state that several instances must agree on is kept (<c>Shared:Store</c>, ADR-0011).</summary>
public enum SharedStoreKind
{
    /// <summary>Process memory: right for one instance; with several, each counts on its own.</summary>
    InMemory,

    /// <summary>Redis (<c>Redis:*</c>): sign-in failures, send limits and the turn of a mailbox are shared by every instance.</summary>
    Redis,
}

/// <summary>Bound to the "Shared" section.</summary>
public sealed class SharedStateOptions
{
    public const string SectionName = "Shared";

    /// <summary>Where sign-in failure counters, send limits and the locks that serialize a mailbox's changes live.</summary>
    public SharedStoreKind Store { get; set; } = SharedStoreKind.InMemory;

    /// <summary>How long a request waits for a lock held by another instance before it is refused with 503.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:05:00")]
    public TimeSpan LockWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a lock lives if its holder dies without letting it go; longer than the work done under it.</summary>
    [Range(typeof(TimeSpan), "00:00:05", "00:10:00")]
    public TimeSpan LockLease { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>The shared state in Redis needs the Redis connection.</summary>
public sealed class SharedStateOptionsValidator(IOptions<RedisOptions> redis) : IValidateOptions<SharedStateOptions>
{
    public ValidateOptionsResult Validate(string? name, SharedStateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Store == SharedStoreKind.Redis && string.IsNullOrWhiteSpace(redis.Value.ConnectionString))
        {
            return ValidateOptionsResult.Fail("Redis:ConnectionString is required when Shared:Store is Redis.");
        }

        if (options.LockLease <= options.LockWait)
        {
            return ValidateOptionsResult.Fail("Shared:LockLease must be longer than Shared:LockWait.");
        }

        return ValidateOptionsResult.Success;
    }
}

/// <summary>The shared state cannot be reached (Redis is away). What is guarded by it is refused, never let through without its check.</summary>
public sealed class SharedStateUnavailableException : Exception
{
    public SharedStateUnavailableException()
    {
        Vinette.Api.Endpoints.AppMetrics.SharedStateUnreachable();
    }

    public SharedStateUnavailableException(string message)
        : base(message)
    {
        Vinette.Api.Endpoints.AppMetrics.SharedStateUnreachable();
    }

    public SharedStateUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
        Vinette.Api.Endpoints.AppMetrics.SharedStateUnreachable();
    }
}
