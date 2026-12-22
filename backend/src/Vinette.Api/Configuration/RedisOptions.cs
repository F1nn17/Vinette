using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Vinette.Api.Configuration;

/// <summary>Where sessions are kept (<c>Session:Store</c>).</summary>
public enum SessionStoreKind
{
    /// <summary>Process memory: one instance, sessions are lost on restart.</summary>
    InMemory,

    /// <summary>Redis: sessions are shared between instances and survive a restart.</summary>
    Redis,
}

/// <summary>Redis connection, used only when <c>Session:Store</c> is <see cref="SessionStoreKind.Redis"/>.</summary>
public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    /// <summary>StackExchange.Redis connection string, e.g. <c>redis:6379,password=...,ssl=true</c>. Contains secrets: never logged.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Prefix of every key Vinette writes, so one Redis can be shared with other applications.</summary>
    [Required(AllowEmptyStrings = false)]
    [StringLength(64)]
    public string KeyPrefix { get; set; } = "vinette:";

    /// <summary>
    /// How many replicas a write that narrows access waits for (<c>WAIT</c>, VIN-341). Not set: one when the connection names Sentinel or a replica was ever seen, otherwise none.
    /// </summary>
    public int? SecurityWriteReplicas { get; set; }

    /// <summary>How long that wait may take before the write is said to be unconfirmed.</summary>
    public TimeSpan SecurityWriteTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How far back the security journal is kept on the volume and replayed after a failover.</summary>
    public TimeSpan SecurityJournalRetention { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>A connection string is mandatory as soon as sessions are stored in Redis.</summary>
public sealed class RedisOptionsValidator(IOptions<SessionLifetimeOptions> session) : IValidateOptions<RedisOptions>
{
    public ValidateOptionsResult Validate(string? name, RedisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.SecurityWriteReplicas is < 0 or > 5)
        {
            return ValidateOptionsResult.Fail("Redis:SecurityWriteReplicas must be between 0 and 5.");
        }

        // Below the 5 seconds StackExchange.Redis waits for any answer: a longer WAIT would end as a timeout of the client.
        if (options.SecurityWriteTimeout < TimeSpan.FromMilliseconds(50) || options.SecurityWriteTimeout > TimeSpan.FromSeconds(4))
        {
            return ValidateOptionsResult.Fail("Redis:SecurityWriteTimeout must be between 00:00:00.050 and 00:00:04.");
        }

        if (options.SecurityJournalRetention < TimeSpan.FromMinutes(10) || options.SecurityJournalRetention > TimeSpan.FromDays(30))
        {
            return ValidateOptionsResult.Fail("Redis:SecurityJournalRetention must be between 00:10:00 and 30.00:00:00.");
        }

        return session.Value.Store == SessionStoreKind.Redis && string.IsNullOrWhiteSpace(options.ConnectionString)
            ? ValidateOptionsResult.Fail("Redis:ConnectionString is required when Session:Store is Redis.")
            : ValidateOptionsResult.Success;
    }
}
