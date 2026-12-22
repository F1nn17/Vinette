using System.Diagnostics;
using System.Diagnostics.Metrics;
using Vinette.Core.Telemetry;

namespace Vinette.Core.Tests;

/// <summary>The span and the measurement of a call to something outside (VIN-288): the outcome, the attempts, and nothing but fixed words.</summary>
public sealed class ExternalCallsTests
{
    private static readonly string[] FixedTagKeys = ["target", "operation", "outcome"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Capture : IDisposable
    {
        private readonly ActivityListener spans;
        private readonly MeterListener meters = new();
        private readonly string target;

        public Capture(string target)
        {
            this.target = target;
            spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == ExternalCalls.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    if (Equals(a.GetTagItem("vinette.target"), target))
                    {
                        lock (Spans)
                        {
                            Spans.Add(a);
                        }
                    }
                },
            };
            ActivitySource.AddActivityListener(spans);
            meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ExternalCalls.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            meters.SetMeasurementEventCallback<double>(Record);
            meters.SetMeasurementEventCallback<long>(Record);
            meters.Start();
        }

        public List<Activity> Spans { get; } = [];

        public List<(string Name, double Value, Dictionary<string, string?> Tags)> Measurements { get; } = [];

        public void Dispose()
        {
            spans.Dispose();
            meters.Dispose();
        }

        private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            where T : struct
        {
            var map = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString());
            if (map.GetValueOrDefault("target") != target)
            {
                return;
            }

            lock (Measurements)
            {
                Measurements.Add((instrument.Name, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), map));
            }
        }
    }

    [Fact]
    public void A_Call_That_Is_Not_Finished_Counts_As_An_Error()
    {
        using var capture = new Capture("test-error");

        using (_ = ExternalCalls.Start("test-error", "op"))
        {
        }

        var span = Assert.Single(capture.Spans);
        Assert.Equal("error", span.GetTagItem("vinette.outcome"));
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Contains(capture.Measurements, m => m.Name == "vinette.external.call.duration" && m.Tags["outcome"] == "error");
    }

    [Fact]
    public void A_Finished_Call_Carries_The_Outcome_And_The_Attempts()
    {
        using var capture = new Capture("test-retry");

        using (var call = ExternalCalls.Start("test-retry", "read"))
        {
            call.Retry();
            call.Retry();
            call.Finish(ExternalCalls.Outcomes.Ok);
        }

        var span = Assert.Single(capture.Spans);
        Assert.Equal("ok", span.GetTagItem("vinette.outcome"));
        Assert.Equal(3, span.GetTagItem("vinette.attempts"));
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
        Assert.Equal(3, capture.Measurements.Count(m => m.Name == "vinette.external.call.attempts"));
    }

    [Fact]
    public async Task Run_Tells_Ok_Timeout_And_Cancelled_Apart()
    {
        using var capture = new Capture("test-run");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        _ = await ExternalCalls.RunAsync("test-run", "ok", _ => Task.FromResult(1), Token);
        _ = await Assert.ThrowsAsync<TimeoutException>(() => ExternalCalls.RunAsync("test-run", "slow", _ => throw new TimeoutException(), Token));
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => ExternalCalls.RunAsync("test-run", "late", _ => throw new OperationCanceledException(), Token));
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => ExternalCalls.RunAsync("test-run", "gone", _ => throw new OperationCanceledException(), cancelled.Token));

        var outcomes = capture.Spans.ToDictionary(s => (string)s.GetTagItem("vinette.operation")!, s => (string)s.GetTagItem("vinette.outcome")!);
        Assert.Equal("ok", outcomes["ok"]);
        Assert.Equal("timeout", outcomes["slow"]);
        Assert.Equal("timeout", outcomes["late"]);
        Assert.Equal("cancelled", outcomes["gone"]);
    }

    [Fact]
    public void A_Span_And_A_Measurement_Hold_Only_The_Fixed_Tags()
    {
        using var capture = new Capture("test-tags");

        using (var call = ExternalCalls.Start("test-tags", "send"))
        {
            call.Finish(ExternalCalls.Outcomes.Refused);
        }

        var span = Assert.Single(capture.Spans);
        Assert.Equal(["vinette.attempts", "vinette.operation", "vinette.outcome", "vinette.target"], span.TagObjects.Select(t => t.Key).Order(StringComparer.Ordinal));
        Assert.All(capture.Measurements, m => Assert.All(m.Tags.Keys, key => Assert.Contains(key, FixedTagKeys)));
    }
}
