using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Vinette.Core.Telemetry;

/// <summary>
/// One span and one measurement for every call from Vinette to something outside the process (mail submission, calendars,
/// contacts, filters, key servers, push services, webhooks, the identity provider, Redis). The source and the meter are
/// <see cref="Name"/>. Only fixed words travel with them: the kind of target (<see cref="Targets"/>), the operation, the outcome
/// and the number of attempts. Never an address, a host name from a user, a path, a mailbox, a message or a secret, so
/// nothing here needs filtering later. Both cost nothing while nothing listens.
/// </summary>
public static class ExternalCalls
{
    public const string Name = "Vinette.External";

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("vinette.external.call.duration", "s", "Time of a call to something outside the process, by target kind, operation and outcome (ok, error, timeout, cancelled, refused).");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("vinette.external.call.attempts", "{attempt}", "Attempts of calls to something outside the process, by target kind and operation (a retry counts again).");

    /// <summary>The kinds of target. A closed list: a span or a series never gets a name that a user or a server chose.</summary>
    public static class Targets
    {
        public const string Smtp = "smtp";
        public const string Sieve = "managesieve";
        public const string Dav = "dav";
        public const string Wkd = "wkd";
        public const string Push = "webpush";
        public const string Webhook = "webhook";
        public const string Oidc = "oidc";
        public const string Redis = "redis";
    }

    /// <summary>The outcomes of a call. A closed list as well.</summary>
    public static class Outcomes
    {
        public const string Ok = "ok";
        public const string Error = "error";
        public const string Timeout = "timeout";
        public const string Cancelled = "cancelled";
        public const string Refused = "refused";
    }

    /// <summary>Starts the measurement of a call. Dispose the result when the call is over; <see cref="Measurement.Finish(string)"/> sets the outcome (default: error if it was not called).</summary>
    /// <param name="target">One of <see cref="Targets"/>.</param>
    /// <param name="operation">A fixed word for the operation (send, search, put, deliver, exchange…), never data.</param>
    public static Measurement Start(string target, string operation)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentException.ThrowIfNullOrEmpty(operation);
        return new Measurement(target, operation);
    }

    /// <summary>Runs <paramref name="action"/> as one measured call: ok when it returns, cancelled or timeout or error when it throws.</summary>
    public static async Task<T> RunAsync<T>(string target, string operation, Func<Measurement, Task<T>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var call = Start(target, operation);
        try
        {
            var result = await action(call).ConfigureAwait(false);
            call.Finish(Outcomes.Ok);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            call.Finish(Outcomes.Cancelled);
            throw;
        }
        catch (OperationCanceledException)
        {
            call.Finish(Outcomes.Timeout);
            throw;
        }
        catch (TimeoutException)
        {
            call.Finish(Outcomes.Timeout);
            throw;
        }
    }

    /// <summary>Same as <see cref="RunAsync{T}"/> for a call with no result.</summary>
    public static Task RunAsync(string target, string operation, Func<Measurement, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return RunAsync<bool>(target, operation, async call =>
        {
            await action(call).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    /// <summary>One measured call.</summary>
    public sealed class Measurement : IDisposable
    {
        private readonly string target;
        private readonly string operation;
        private readonly Activity? span;
        private readonly long started = Stopwatch.GetTimestamp();
        private string? outcome;
        private int attempts;

        internal Measurement(string target, string operation)
        {
            this.target = target;
            this.operation = operation;
            span = Source.StartActivity("external " + target + " " + operation, ActivityKind.Client);
            _ = span?.SetTag("vinette.target", target);
            _ = span?.SetTag("vinette.operation", operation);
            Attempt();
        }

        /// <summary>Counts one more attempt (a retry). The first attempt is counted when the call starts.</summary>
        public void Retry() => Attempt();

        /// <summary>Sets the outcome; the last word wins. Use <see cref="Outcomes"/>.</summary>
        public void Finish(string result) => outcome = result;

        public void Dispose()
        {
            var result = outcome ?? Outcomes.Error;
            Duration.Record(
                Stopwatch.GetElapsedTime(started).TotalSeconds,
                new KeyValuePair<string, object?>("target", target),
                new KeyValuePair<string, object?>("operation", operation),
                new KeyValuePair<string, object?>("outcome", result));
            if (span is not null)
            {
                _ = span.SetTag("vinette.outcome", result);
                _ = span.SetTag("vinette.attempts", attempts);
                _ = span.SetStatus(result == Outcomes.Ok ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
                span.Dispose();
            }
        }

        private void Attempt()
        {
            attempts++;
            Attempts.Add(1, new KeyValuePair<string, object?>("target", target), new KeyValuePair<string, object?>("operation", operation));
        }
    }
}
