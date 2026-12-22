using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Api.Push;
using Vinette.Api.SharedState;
using Vinette.Core.Telemetry;

namespace Vinette.Api.Tests;

/// <summary>What an administrator can watch (VIN-288): the meters exist under the documented names, the calls leave spans, and nothing private goes with them.</summary>
public sealed class ObservabilityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Answer(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    /// <summary>Collects what the application meters report, by instrument name.</summary>
    private sealed class Meters : IDisposable
    {
        private readonly MeterListener listener = new();

        public Meters(params string[] meterNames)
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (meterNames.Contains(instrument.Meter.Name))
                {
                    Published.Add(instrument.Name);
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>(Record);
            listener.SetMeasurementEventCallback<double>(Record);
            listener.Start();
        }

        public List<string> Published { get; } = [];

        public List<(string Name, double Value, string Tags)> Seen { get; } = [];

        public void Observe() => listener.RecordObservableInstruments();

        public void Dispose() => listener.Dispose();

        private void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
            where T : struct
        {
            var text = string.Join(',', tags.ToArray().Select(t => t.Key + "=" + t.Value));
            lock (Seen)
            {
                Seen.Add((instrument.Name, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), text));
            }
        }
    }

    [Fact]
    public void The_Meters_Of_The_Alerts_Are_There_Under_Their_Documented_Names()
    {
        // The meters are made on first use; the listener must come after them to be told about each instrument.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(AppMetrics).TypeHandle);
        using (ExternalCalls.Start(ExternalCalls.Targets.Dav, "get"))
        {
        }

        using var meters = new Meters(AppMetrics.MeterName, ExternalCalls.Name);
        using (ExternalCalls.Start(ExternalCalls.Targets.Dav, "get"))
        {
        }

        meters.Observe();

        string[] expected =
        [
            "vinette.shared_state.unavailable",
            "vinette.shared_state.conflicts",
            "vinette.requests.refused",
            "vinette.webhooks.deliveries",
            "vinette.webhooks.queued",
            "vinette.webhooks.oldest.age",
            "vinette.scheduled.due",
            "vinette.scheduled.oldest.overdue",
            "vinette.external.call.duration",
            "vinette.external.call.attempts",
        ];
        Assert.All(expected, name => Assert.Contains(name, meters.Published));
    }

    [Fact]
    public void A_Shared_State_That_Cannot_Be_Reached_Is_Counted_Where_It_Is_Raised()
    {
        using var meters = new Meters(AppMetrics.MeterName);

        _ = new SharedStateUnavailableException("away");
        AppMetrics.SharedWriteConflict("app-tokens");
        AppMetrics.RequestRefused("transfer_busy");
        AppMetrics.WebhookAnnouncement("delivered");

        Assert.Contains(meters.Seen, m => m.Name == "vinette.shared_state.unavailable" && m.Value == 1);
        Assert.Contains(meters.Seen, m => m.Name == "vinette.shared_state.conflicts" && m.Tags == "kind=app-tokens");
        Assert.Contains(meters.Seen, m => m.Name == "vinette.requests.refused" && m.Tags == "reason=transfer_busy");
        Assert.Contains(meters.Seen, m => m.Name == "vinette.webhooks.deliveries" && m.Tags == "outcome=delivered");
    }

    [Fact]
    public void The_Queue_Gauges_Show_What_The_Last_Round_Saw()
    {
        using var meters = new Meters(AppMetrics.MeterName);

        AppMetrics.WebhookRoundBegin();
        AppMetrics.WebhookSeen(3, TimeSpan.FromSeconds(10));
        AppMetrics.WebhookSeen(2, TimeSpan.FromSeconds(40));
        AppMetrics.WebhookRoundEnd();
        AppMetrics.ScheduledSweep(4, TimeSpan.FromSeconds(90));
        meters.Observe();

        Assert.Contains(meters.Seen, m => m.Name == "vinette.webhooks.queued" && m.Value == 5);
        Assert.Contains(meters.Seen, m => m.Name == "vinette.webhooks.oldest.age" && m.Value == 40);
        Assert.Contains(meters.Seen, m => m.Name == "vinette.scheduled.due" && m.Value == 4);
        Assert.Contains(meters.Seen, m => m.Name == "vinette.scheduled.oldest.overdue" && m.Value == 90);
    }

    [Fact]
    public async Task A_Push_Call_Leaves_A_Span_Without_The_Address_Of_The_Device_And_Counts_Its_Outcome()
    {
        const string secretEndpoint = "https://push.example.net/send/secret-capability-xyz";
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == ExternalCalls.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (Equals(a.GetTagItem("vinette.target"), "webpush"))
                {
                    lock (spans)
                    {
                        spans.Add(a);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var meters = new Meters(ExternalCalls.Name);
        var (priv, pub) = WebPushCryptoTests.NewVapidKeys();
        using var sender = new PushSender(
            Options.Create(new PushOptions { Enabled = true, VapidPrivateKey = priv, VapidPublicKey = pub, Subject = "mailto:admin@example.org" }),
            TimeProvider.System,
            new HttpClient(new Answer(HttpStatusCode.ServiceUnavailable)));
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = browser.ExportParameters(false);
        var device = new PushSubscriptionEntry("d1", secretEndpoint, WebPushCrypto.Base64Url([0x04, .. p.Q.X!, .. p.Q.Y!]), WebPushCrypto.Base64Url(RandomNumberGenerator.GetBytes(16)), "Test", DateTimeOffset.UtcNow);

        _ = await sender.SendNewMailAsync(device, Token);

        var span = Assert.Single(spans);
        Assert.Equal("refused", span.GetTagItem("vinette.outcome"));
        Assert.All(span.TagObjects, tag => Assert.DoesNotContain("secret-capability", tag.Value?.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain("secret-capability", span.DisplayName, StringComparison.Ordinal);
        Assert.Equal(["vinette.attempts", "vinette.operation", "vinette.outcome", "vinette.target"], span.TagObjects.Select(t => t.Key).Order(StringComparer.Ordinal));
        // Other tests run in parallel and may record into the same meters at this moment: read under the lock the recorder writes under.
        lock (meters.Seen)
        {
            Assert.Contains(meters.Seen, m => m.Name == "vinette.external.call.duration" && m.Tags.Contains("target=webpush", StringComparison.Ordinal) && m.Tags.Contains("outcome=refused", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_Finished_External_Span_Passes_The_Filter_Of_The_Exporter_Whole()
    {
        using var source = new ActivitySource("Vinette.Tests.Observability");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == source.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var span = source.StartActivity("external webpush send")!;
        _ = span.SetTag("vinette.target", "webpush");
        _ = span.SetTag("vinette.operation", "send");
        _ = span.SetTag("vinette.outcome", "ok");
        _ = span.SetTag("vinette.attempts", 1);
        _ = span.SetTag("url.full", "https://push.example.net/send/secret");

        new RequestTagsProcessor().OnEnd(span);

        Assert.Equal("webpush", span.GetTagItem("vinette.target"));
        Assert.Equal(1, span.GetTagItem("vinette.attempts"));
        Assert.Null(span.GetTagItem("url.full"));
    }
}
