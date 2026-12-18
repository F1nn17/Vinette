using System.Diagnostics.Metrics;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>The metrics one connection manager emits (VIN-035), read through a listener bound to that manager's own meter.</summary>
public sealed class MailMetricsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class FakeSession : IMailSession
    {
        public bool IsConnected { get; private set; } = true;

        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<MailFolderInfo>> GetFoldersAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<MailFolderInfo>>([]);


        public Task<MailQuota?> GetQuotaAsync(CancellationToken cancellationToken) => Task.FromResult<MailQuota?>(null);

        public Task MarkReceiptSentAsync(MessageId id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MessageSource> GetMessageAsync(MessageId id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MessageFlagState> UpdateFlagsAsync(MessageId id, MessageFlagChange change, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MessageId?> MoveMessageAsync(MessageId id, string targetFolder, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteMessagePermanentlyAsync(MessageId id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<MovedMessage>> MoveMessagesAsync(IReadOnlyList<MessageId> ids, string targetFolder, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<MessageId>> UpdateFlagsOfManyAsync(IReadOnlyList<MessageId> ids, MessageFlagChange change, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetLabelsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> UpdateMessageLabelsAsync(MessageId id, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<LabeledMessages> ListLabeledMessagesAsync(string label, int limit, bool includePreview, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> DeleteMessagesPermanentlyAsync(IReadOnlyList<MessageId> ids, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> EmptyFolderAsync(string folder, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string> CreateFolderAsync(string? parentPath, string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string> MoveFolderAsync(string path, string? newParentPath, string newName, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteFolderAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SetFolderSubscribedAsync(string path, bool subscribed, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> MarkFolderReadAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task WatchInboxAsync(Func<MailboxEvent, ValueTask> onChange, TimeSpan restartAfter, MailboxWatchState state, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MessageId?> AppendMessageAsync(string folder, ReadOnlyMemory<byte> message, bool seen, bool draft, DateTimeOffset sentAt, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> RenameLabelAsync(string oldName, string? newName, CancellationToken cancellationToken) => throw new NotSupportedException();



        public Task<MessagePage> ListMessagesAsync(MessageListQuery query, CancellationToken cancellationToken) => Task.FromResult(new MessagePage(1, [], null, 0));

        public Task<MessageSearchResult> SearchMessagesAsync(MessageSearchRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MessageSearchResult> GetConversationAsync(MessageId id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<MessageId>> SnoozeMessagesAsync(IReadOnlyList<MessageId> ids, DateTimeOffset until, ISnoozeSchedule schedule, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetReminderAsync(MessageId id, DateTimeOffset at, ISnoozeSchedule schedule, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WakeResult> WakeDueAsync(string ownAddress, string? sentFolder, DateTimeOffset now, ISnoozeSchedule schedule, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeFactory : IMailSessionFactory
    {
        public Exception? FailWith { get; set; }

        public Task<IMailSession> OpenAsync(MailCredentials credentials, CancellationToken cancellationToken) =>
            FailWith is not null ? throw FailWith : Task.FromResult<IMailSession>(new FakeSession());
    }

    private sealed class Recorder : IDisposable
    {
        private readonly MeterListener listener = new();

        public Recorder(Meter meter)
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter == meter)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Add(i.Name, value, tags));
            listener.SetMeasurementEventCallback<int>((i, value, tags, _) => Add(i.Name, value, tags));
            listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Add(i.Name, 1, tags));
            listener.Start();
        }

        public Dictionary<string, long> Totals { get; } = [];

        public void Observe() => listener.RecordObservableInstruments();

        public long Get(string name, string? tag = null) => Totals.GetValueOrDefault(tag is null ? name : $"{name}|{tag}");

        private void Add(string name, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            Totals[name] = Totals.GetValueOrDefault(name) + value;
            foreach (var tag in tags)
            {
                var key = $"{name}|{tag.Value}";
                Totals[key] = Totals.GetValueOrDefault(key) + value;
            }
        }

        public void Dispose() => listener.Dispose();
    }

    private static Task<int> Use(MailConnectionManager manager, string session = "s1") =>
        manager.ExecuteAsync(new MailCredentials(session, "alice@vinette.test", "pw"), (_, _) => Task.FromResult(1), Token);

    [Fact]
    public async Task Opening_Using_And_Releasing_A_Connection_Is_Counted()
    {
        await using var manager = new MailConnectionManager(new FakeFactory());
        using var recorder = new Recorder(manager.Metrics.Meter);

        await Use(manager);
        await Use(manager);
        recorder.Observe();
        Assert.Equal(1, recorder.Get("vinette.mail.connections.open")); // the gauge reads the current value
        await manager.ReleaseAsync("s1", Token);

        Assert.Equal(1, recorder.Get("vinette.mail.connections.opened"));
        Assert.Equal(1, recorder.Get("vinette.mail.connections.closed", "released"));
        Assert.Equal(2, recorder.Get("vinette.mail.command.duration", "ok"));
    }

    [Fact]
    public async Task A_Command_Is_One_Span_With_Only_A_Fixed_Outcome()
    {
        // The source is static, so spans of tests that run at the same time arrive here too: only those of this test's own trace are looked at.
        using var root = new System.Diagnostics.ActivitySource("Vinette.Tests.Mail.Root");
        var spans = new List<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == MailMetrics.ActivitySourceName || source.Name == root.Name,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span => { lock (spans) { spans.Add(span); } },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var manager = new MailConnectionManager(new FakeFactory());

        System.Diagnostics.ActivityTraceId traceId;
        using (var parent = root.StartActivity("test")!)
        {
            traceId = parent.TraceId;
            await Use(manager);
        }

        System.Diagnostics.Activity[] mine;
        lock (spans)
        {
            mine = [.. spans.Where(x => x.TraceId == traceId && x.OperationName == "mail.command")];
        }

        var span = Assert.Single(mine);
        Assert.Equal("ok", span.GetTagItem("vinette.outcome"));
        Assert.DoesNotContain(span.TagObjects, t => (t.Value?.ToString() ?? string.Empty).Contains("alice", StringComparison.Ordinal)); // no address on a span
    }

    [Fact]
    public async Task Idle_Closing_And_Shutdown_Are_Told_Apart()
    {
        var clock = new ManualClock();
        var manager = new MailConnectionManager(new FakeFactory(), null, clock);
        using var recorder = new Recorder(manager.Metrics.Meter);
        await Use(manager, "a");
        clock.Advance(TimeSpan.FromMinutes(10));
        _ = await manager.CloseIdleAsync(TimeSpan.FromMinutes(5), Token);
        await Use(manager, "b");

        await manager.DisposeAsync();

        Assert.Equal(1, recorder.Get("vinette.mail.connections.closed", "idle"));
        Assert.Equal(1, recorder.Get("vinette.mail.connections.closed", "shutdown"));
    }

    [Fact]
    public async Task Failures_Are_Counted_By_Kind_And_Never_By_User()
    {
        var factory = new FakeFactory { FailWith = new MailUnavailableException("down") };
        await using var manager = new MailConnectionManager(factory, new MailReconnectPolicy(2, TimeSpan.Zero, 1, 0));
        using var recorder = new Recorder(manager.Metrics.Meter);

        await Assert.ThrowsAsync<MailUnavailableException>(() => Use(manager));
        factory.FailWith = new MailAccessRevokedException("changed");
        await Assert.ThrowsAsync<MailAccessRevokedException>(() => Use(manager, "s2"));

        Assert.Equal(1, recorder.Get("vinette.mail.errors", "unavailable"));
        Assert.Equal(1, recorder.Get("vinette.mail.errors", "revoked"));
        Assert.Equal(2, recorder.Get("vinette.mail.reconnects"));
        Assert.DoesNotContain(recorder.Totals.Keys, k => k.Contains('@', StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Busy_Refusal_Is_Counted()
    {
        var limits = new MailConnectionLimits(1, 10, TimeSpan.FromMilliseconds(50));
        await using var manager = new MailConnectionManager(new FakeFactory(), null, null, limits);
        using var recorder = new Recorder(manager.Metrics.Meter);
        await Use(manager, "one");

        await Assert.ThrowsAsync<MailBusyException>(() => Use(manager, "two"));

        Assert.Equal(1, recorder.Get("vinette.mail.errors", "busy"));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }
}
