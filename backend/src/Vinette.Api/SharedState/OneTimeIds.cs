using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>
/// Identifiers that may be used once (the <c>jti</c> of a logout token, VIN-333): remembered for as long as the thing that carries them would still
/// be taken, in this process's memory (one instance) or in Redis (several, so that a second instance refuses what the first has seen).
/// </summary>
public interface IOneTimeIds
{
    /// <summary>True the first time <paramref name="id"/> is seen within <paramref name="lifetime"/>.</summary>
    ValueTask<bool> TryUseAsync(string id, TimeSpan lifetime, CancellationToken cancellationToken);

    /// <summary>Forgets <paramref name="id"/>: what it asked for was not done, so it may be sent again.</summary>
    ValueTask ReleaseAsync(string id, CancellationToken cancellationToken);
}

/// <summary>Bounded: when it is full after the old ones are dropped, a new identifier is refused rather than let through unremembered.</summary>
public sealed class InMemoryOneTimeIds(TimeProvider time) : IOneTimeIds
{
    internal const int MaxIds = 20_000;

    private readonly ConcurrentDictionary<string, DateTimeOffset> used = new(StringComparer.Ordinal);

    public ValueTask<bool> TryUseAsync(string id, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (used.TryGetValue(id, out var until))
        {
            return ValueTask.FromResult(until <= now && used.TryUpdate(id, now + lifetime, until));
        }

        if (used.Count >= MaxIds)
        {
            foreach (var pair in used.Where(p => p.Value <= now))
            {
                _ = used.TryRemove(pair);
            }

            if (used.Count >= MaxIds)
            {
                return ValueTask.FromResult(false);
            }
        }

        return ValueTask.FromResult(used.TryAdd(id, now + lifetime));
    }

    public ValueTask ReleaseAsync(string id, CancellationToken cancellationToken)
    {
        _ = used.TryRemove(id, out _);
        return ValueTask.CompletedTask;
    }
}

/// <summary><c>SET NX PX</c> under the hash of the identifier. Redis away: <see cref="SharedStateUnavailableException"/>, never "not seen".</summary>
public sealed class RedisOneTimeIds(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions) : IOneTimeIds
{
    private RedisKey Key(string id) => redisOptions.Value.KeyPrefix + "once:" + RedisSessionStore.Digest(id);

    public async ValueTask<bool> TryUseAsync(string id, TimeSpan lifetime, CancellationToken cancellationToken) =>
        await RedisGuard.RunAsync(() => redis.GetDatabase().StringSetAsync(Key(id), 1, lifetime, When.NotExists)).ConfigureAwait(false);

    public async ValueTask ReleaseAsync(string id, CancellationToken cancellationToken) =>
        _ = await RedisGuard.RunAsync(() => redis.GetDatabase().KeyDeleteAsync(Key(id))).ConfigureAwait(false);
}
