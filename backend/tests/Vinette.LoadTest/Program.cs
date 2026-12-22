using System.Diagnostics;
using System.Text.Json;
using Vinette.LoadTest;

/// <summary>The entry point (a named class: the test project that reads this assembly already has a <c>Program</c> of its own).</summary>
internal static class LoadTestProgram
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> Main(string[] args)
    {
        RunOptions? options;
        try
        {
            options = RunOptions.Parse(args);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or UriFormatException)
        {
            Console.Error.WriteLine(exception.Message);
            Console.Error.WriteLine(RunOptions.Usage);
            return 2;
        }

        if (options is null)
        {
            Console.WriteLine(RunOptions.Usage);
            return 0;
        }

        Console.WriteLine($"Load test of {options.Url}, profile {options.Profile}: {options.Users} users, {options.Duration.TotalSeconds:0}s after a {options.RampUp.TotalSeconds:0}s ramp-up.");
        var stats = new Stats();
        var watch = Stopwatch.StartNew();
        var started = DateTimeOffset.UtcNow;
        var until = started + options.RampUp + options.Duration;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        var users = Enumerable.Range(0, options.Users).Select(async number =>
        {
            // Spread the starts over the ramp-up, so that the target is not hit by every sign-in at once.
            await Task.Delay(TimeSpan.FromMilliseconds(options.RampUp.TotalMilliseconds * number / options.Users), stop.Token).ConfigureAwait(false);
            using var user = new User(options, stats, number);
            await user.RunAsync(until, stop.Token).ConfigureAwait(false);
        }).ToList();

        try
        {
            await Task.WhenAll(users);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Stopped.");
        }

        watch.Stop();
        var summary = stats.Summarize(watch.Elapsed);
        Console.WriteLine();
        Console.WriteLine($"{"action",-10} {"requests",9} {"failed",7} {"p50 ms",8} {"p95 ms",8} {"p99 ms",8} {"max ms",8}");
        foreach (var action in summary.Actions)
        {
            Console.WriteLine($"{action.Action,-10} {action.Requests,9} {action.Failed,7} {action.P50Ms,8:0} {action.P95Ms,8:0} {action.P99Ms,8:0} {action.MaxMs,8:0}");
        }

        Console.WriteLine();
        Console.WriteLine($"{summary.Requests} requests in {summary.Seconds:0.0}s = {summary.RequestsPerSecond:0.0}/s; failed {summary.Failed} ({summary.ErrorRate:P2}); signed in {summary.SignedIn}, sign-in failed {summary.SignInFailed}; live channel opened {summary.LiveOpened}, failed {summary.LiveFailed}, frames {summary.LiveFrames}.");
        foreach (var (failure, count) in summary.Failures.Take(10))
        {
            Console.WriteLine($"  {count,6} x {failure}");
        }

        if (options.Out is not null)
        {
            await File.WriteAllTextAsync(options.Out, JsonSerializer.Serialize(summary, Json));
        }

        var failed = false;
        if (summary.SignedIn == 0)
        {
            Console.Error.WriteLine("FAIL: no user could sign in.");
            failed = true;
        }

        if (options.MaxErrorRate is { } maxRate && summary.ErrorRate > maxRate)
        {
            Console.Error.WriteLine($"FAIL: error rate {summary.ErrorRate:P2} is above {maxRate:P2}.");
            failed = true;
        }

        if (options.MaxListP95Ms is { } maxList && summary.Actions.FirstOrDefault(a => a.Action == "list") is { } list && list.P95Ms > maxList)
        {
            Console.Error.WriteLine($"FAIL: listing a folder has p95 {list.P95Ms:0} ms, above {maxList:0} ms.");
            failed = true;
        }

        foreach (var (action, limit) in options.MaxP95Ms)
        {
            if (summary.Actions.FirstOrDefault(a => a.Action == action) is not { } found)
            {
                Console.Error.WriteLine($"FAIL: the limit for '{action}' is set, but the run made no such request.");
                failed = true;
            }
            else if (found.P95Ms > limit)
            {
                Console.Error.WriteLine($"FAIL: {action} has p95 {found.P95Ms:0} ms, above {limit:0} ms.");
                failed = true;
            }
        }

        return failed ? 1 : 0;
    }
}
