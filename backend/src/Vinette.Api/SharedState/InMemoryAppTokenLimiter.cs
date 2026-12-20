using System.Collections.Concurrent;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="IAppTokenLimiter"/> in the memory of this process (right for one instance). The table is bounded: when it is full the counters of past minutes go,
/// and if it is still full a name that is not in it is refused (it is not let through, and the table is not wiped, so a flood of names cannot reset the others).
/// </summary>
public sealed class InMemoryAppTokenLimiter(TimeProvider time) : IAppTokenLimiter
{
    internal const int MaxNames = 50_000;

    private readonly ConcurrentDictionary<string, (long Window, int Count)> counters = new(StringComparer.Ordinal);

    public ValueTask<TokenLimitDecision> HitAsync(string scope, string key, int max, CancellationToken cancellationToken)
    {
        var (window, retry) = Now();
        var name = scope + ":" + key;
        if (counters.Count >= MaxNames && !counters.ContainsKey(name))
        {
            Sweep(window);
            if (counters.Count >= MaxNames)
            {
                return ValueTask.FromResult(new TokenLimitDecision(false, retry));
            }
        }

        var entry = counters.AddOrUpdate(name, (window, 1), (_, current) => current.Window == window ? (window, current.Count + 1) : (window, 1));
        return ValueTask.FromResult(new TokenLimitDecision(entry.Count <= max, retry));
    }

    public ValueTask<TokenLimitDecision> PeekAsync(string scope, string key, int max, CancellationToken cancellationToken)
    {
        var (window, retry) = Now();
        var over = counters.TryGetValue(scope + ":" + key, out var entry) && entry.Window == window && entry.Count >= max;
        return ValueTask.FromResult(new TokenLimitDecision(!over, retry));
    }

    private (long Window, int RetryAfter) Now()
    {
        var seconds = time.GetUtcNow().ToUnixTimeSeconds();
        return (seconds / 60, (int)(60 - (seconds % 60)));
    }

    private void Sweep(long window)
    {
        foreach (var pair in counters)
        {
            if (pair.Value.Window != window)
            {
                _ = counters.TryRemove(pair);
            }
        }
    }
}
