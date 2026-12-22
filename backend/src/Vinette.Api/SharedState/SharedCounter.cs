namespace Vinette.Api.SharedState;

/// <summary>What <see cref="ISharedCounter"/> answers: how many hits the name has in the current window, and how long until the window is over.</summary>
/// <param name="Count">Hits in the window including this one (for a hit); <see cref="long.MaxValue"/> when the counter cannot take the name and must not let it through.</param>
/// <param name="RetryAfterSeconds">Whole seconds until the window ends (at least 1).</param>
public readonly record struct CounterReading(long Count, int RetryAfterSeconds);

/// <summary>
/// A counter of hits per name in fixed windows (ADR-0011, ADR-0030, VIN-294): the one primitive that the limits of app tokens are built on, in memory for one instance and in Redis (one Lua script
/// per hit) when instances must share the count. It only counts; what is allowed is decided by the caller (a limiter compares the count with its maximum). A counter that cannot be read never
/// answers "zero": the Redis one throws <see cref="SharedStateUnavailableException"/> (the caller answers 503), the memory one answers <see cref="long.MaxValue"/> for a name it has no room for.
/// </summary>
public interface ISharedCounter
{
    /// <summary>Counts one hit of <paramref name="key"/> in <paramref name="scope"/> in the current window of <paramref name="window"/>.</summary>
    ValueTask<CounterReading> HitAsync(string scope, string key, TimeSpan window, CancellationToken cancellationToken);

    /// <summary>The same reading without counting a hit.</summary>
    ValueTask<CounterReading> PeekAsync(string scope, string key, TimeSpan window, CancellationToken cancellationToken);
}
