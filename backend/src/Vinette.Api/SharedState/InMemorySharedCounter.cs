using System.Collections.Concurrent;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="ISharedCounter"/> in the memory of this process (right for one instance). The windows are aligned to the clock (a minute is a minute of the wall clock). The table is bounded: when it
/// is full the counters of past windows go, and if it is still full a name that is not in it is refused with <see cref="long.MaxValue"/> (it is not let through, and the table is not wiped, so a
/// flood of names cannot reset the others).
/// </summary>
public sealed class InMemorySharedCounter(TimeProvider time) : ISharedCounter
{
    internal const int MaxNames = 50_000;

    private readonly ConcurrentDictionary<string, (long Window, long Count)> counters = new(StringComparer.Ordinal);

    public ValueTask<CounterReading> HitAsync(string scope, string key, TimeSpan window, CancellationToken cancellationToken)
    {
        var (index, retry) = Now(window);
        var name = Name(scope, key, window);
        if (counters.Count >= MaxNames && !counters.ContainsKey(name))
        {
            Sweep(window);
            if (counters.Count >= MaxNames)
            {
                return ValueTask.FromResult(new CounterReading(long.MaxValue, retry));
            }
        }

        var entry = counters.AddOrUpdate(name, (index, 1), (_, current) => current.Window == index ? (index, current.Count + 1) : (index, 1));
        return ValueTask.FromResult(new CounterReading(entry.Count, retry));
    }

    public ValueTask<CounterReading> PeekAsync(string scope, string key, TimeSpan window, CancellationToken cancellationToken)
    {
        var (index, retry) = Now(window);
        var count = counters.TryGetValue(Name(scope, key, window), out var entry) && entry.Window == index ? entry.Count : 0;
        return ValueTask.FromResult(new CounterReading(count, retry));
    }

    private static string Name(string scope, string key, TimeSpan window)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentNullException.ThrowIfNull(key);
        _ = window;
        return scope + ":" + key;
    }

    private (long Index, int RetryAfter) Now(TimeSpan window)
    {
        var length = Math.Max(1, (long)window.TotalSeconds);
        var seconds = time.GetUtcNow().ToUnixTimeSeconds();
        return (seconds / length, (int)(length - (seconds % length)));
    }

    private void Sweep(TimeSpan window)
    {
        var (index, _) = Now(window);
        foreach (var pair in counters)
        {
            if (pair.Value.Window != index)
            {
                _ = counters.TryRemove(pair);
            }
        }
    }
}
