using System.Collections.Concurrent;

namespace Vinette.LoadTest;

/// <summary>What the users measured: the time of every request by the kind of action, the failures by status, the live channel.</summary>
internal sealed class Stats
{
    private readonly ConcurrentDictionary<string, ConcurrentBag<double>> times = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> failures = new(StringComparer.Ordinal);

    /// <summary>Rows that are not requests: how long the live channel took to tell of a new mail, and how many uploads the one-at-a-time rule turned away. They stay out of the totals.</summary>
    private static readonly HashSet<string> Derived = new(["live-event", "import-busy"], StringComparer.Ordinal);

    private int signedIn;
    private int signInFailed;
    private int liveOpened;
    private int liveFailed;
    private long liveFrames;

    public void Record(string action, double milliseconds, bool ok, string? failure)
    {
        times.GetOrAdd(action, _ => []).Add(milliseconds);
        if (!ok)
        {
            _ = failures.AddOrUpdate(action + ": " + (failure ?? "failed"), 1, (_, count) => count + 1);
        }
    }

    public void SignedIn(bool ok)
    {
        if (ok)
        {
            _ = Interlocked.Increment(ref signedIn);
        }
        else
        {
            _ = Interlocked.Increment(ref signInFailed);
        }
    }

    public void LiveOpened(bool ok)
    {
        if (ok)
        {
            _ = Interlocked.Increment(ref liveOpened);
        }
        else
        {
            _ = Interlocked.Increment(ref liveFailed);
        }
    }

    public void LiveFrame() => Interlocked.Increment(ref liveFrames);

    public Summary Summarize(TimeSpan elapsed)
    {
        var actions = times.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var sorted = pair.Value.Order().ToArray();
            var bad = failures.Where(f => f.Key.StartsWith(pair.Key + ": ", StringComparison.Ordinal)).Sum(f => f.Value);
            return new ActionSummary(pair.Key, sorted.Length, bad, Percentile(sorted, 0.50), Percentile(sorted, 0.95), Percentile(sorted, 0.99), sorted.Length == 0 ? 0 : sorted[^1]);
        }).ToList();
        var requests = actions.Where(a => !Derived.Contains(a.Action)).Sum(a => a.Requests);
        var failed = actions.Where(a => !Derived.Contains(a.Action)).Sum(a => a.Failed);
        return new Summary(
            Math.Round(elapsed.TotalSeconds, 1),
            requests,
            failed,
            requests == 0 ? 0 : (double)failed / requests,
            elapsed.TotalSeconds <= 0 ? 0 : Math.Round(requests / elapsed.TotalSeconds, 1),
            signedIn,
            signInFailed,
            liveOpened,
            liveFailed,
            Interlocked.Read(ref liveFrames),
            actions,
            failures.OrderByDescending(f => f.Value).ToDictionary(f => f.Key, f => f.Value));
    }

    /// <summary>The value below which this share of the times lies (nearest rank).</summary>
    internal static double Percentile(double[] sorted, double share)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        var rank = (int)Math.Ceiling(share * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }
}

internal sealed record ActionSummary(string Action, int Requests, int Failed, double P50Ms, double P95Ms, double P99Ms, double MaxMs);

internal sealed record Summary(
    double Seconds,
    int Requests,
    int Failed,
    double ErrorRate,
    double RequestsPerSecond,
    int SignedIn,
    int SignInFailed,
    int LiveOpened,
    int LiveFailed,
    long LiveFrames,
    IReadOnlyList<ActionSummary> Actions,
    IReadOnlyDictionary<string, int> Failures);
