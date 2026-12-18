using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>Ceilings on open mail connections (VIN-034), against a fake mail server.</summary>
public sealed class MailConnectionLimitsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MailCredentials Credentials(string session, string address = "alice@vinette.test") => new(session, address, "pw");

    private sealed class FakeSession : IMailSession
    {
        public bool IsConnected { get; set; } = true;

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
        private int opened;

        public List<FakeSession> Sessions { get; } = [];

        public Exception? FailWith { get; set; }

        public int Opened => Volatile.Read(ref opened);

        public Task<IMailSession> OpenAsync(MailCredentials credentials, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref opened);
            if (FailWith is not null)
            {
                throw FailWith;
            }

            var session = new FakeSession();
            lock (Sessions)
            {
                Sessions.Add(session);
            }

            return Task.FromResult<IMailSession>(session);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    private static MailConnectionManager Manager(IMailSessionFactory factory, int perUser, int total, int waitMs = 100, TimeProvider? clock = null) =>
        new(factory, new MailReconnectPolicy(0, TimeSpan.Zero, 1, 0), clock, new MailConnectionLimits(perUser, total, TimeSpan.FromMilliseconds(waitMs)));

    private static MailConnectionManager SharedManager(IMailSessionFactory factory, IConnectionPermits permits, int total, int waitMs = 100) =>
        new(factory, new MailReconnectPolicy(0, TimeSpan.Zero, 1, 0), null, new MailConnectionLimits(5, total, TimeSpan.FromMilliseconds(waitMs)), permits);

    private static Task<int> UseAsync(MailConnectionManager manager, string session, string address = "alice@vinette.test") =>
        manager.ExecuteAsync(Credentials(session, address), (_, _) => Task.FromResult(1), Token);

    [Fact]
    public async Task A_Mailbox_Over_Its_Limit_Gets_A_Busy_Error_After_Waiting()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 1, total: 10);
        await UseAsync(manager, "phone");

        var busy = await Assert.ThrowsAsync<MailBusyException>(() => UseAsync(manager, "laptop"));

        Assert.True(busy.RetryAfter > TimeSpan.Zero);
        Assert.Equal(1, factory.Opened);
        Assert.Equal(1, await UseAsync(manager, "phone")); // the first session is unaffected
    }

    [Fact]
    public async Task The_Per_Mailbox_Limit_Does_Not_Touch_Other_Mailboxes()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 1, total: 10);
        await UseAsync(manager, "a", "alice@vinette.test");

        await UseAsync(manager, "b", "bob@vinette.test");

        Assert.Equal(2, factory.Opened);
    }

    [Fact]
    public async Task The_Global_Limit_Applies_To_All_Mailboxes()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 5, total: 2);
        await UseAsync(manager, "a", "alice@vinette.test");
        await UseAsync(manager, "b", "bob@vinette.test");

        await Assert.ThrowsAsync<MailBusyException>(() => UseAsync(manager, "c", "carol@vinette.test"));

        Assert.Equal(2, factory.Opened);
    }

    [Fact]
    public async Task A_Failed_Global_Wait_Gives_The_User_Place_Back()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 1, total: 1);
        await UseAsync(manager, "a", "alice@vinette.test");
        await Assert.ThrowsAsync<MailBusyException>(() => UseAsync(manager, "b", "bob@vinette.test"));

        await manager.ReleaseAsync("a", Token);

        Assert.Equal(1, await UseAsync(manager, "b", "bob@vinette.test")); // bob's own place was not lost
    }

    [Fact]
    public async Task A_Waiting_Request_Gets_The_Place_When_Another_Connection_Closes()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 1, total: 10, waitMs: 5000);
        await UseAsync(manager, "phone");

        var waiting = UseAsync(manager, "laptop");
        await Task.Delay(50, Token);
        Assert.False(waiting.IsCompleted);
        await manager.ReleaseAsync("phone", Token);

        Assert.Equal(1, await waiting);
        Assert.Equal(2, factory.Opened);
    }

    [Fact]
    public async Task A_Failed_Open_Gives_Its_Place_Back()
    {
        var factory = new FakeFactory { FailWith = new MailUnavailableException("down") };
        await using var manager = Manager(factory, perUser: 1, total: 1);
        await Assert.ThrowsAsync<MailUnavailableException>(() => UseAsync(manager, "a"));

        factory.FailWith = null;

        Assert.Equal(1, await UseAsync(manager, "a"));
    }

    [Fact]
    public async Task Replacing_A_Dead_Connection_Reuses_The_Same_Place()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 1, total: 1);
        await UseAsync(manager, "a");
        factory.Sessions[0].IsConnected = false;

        Assert.Equal(1, await UseAsync(manager, "a"));
        Assert.Equal(2, factory.Opened);
    }

    [Fact]
    public async Task Closing_An_Idle_Connection_Gives_Its_Place_Back()
    {
        var factory = new FakeFactory();
        var clock = new ManualTimeProvider();
        await using var manager = Manager(factory, perUser: 1, total: 1, clock: clock);
        await UseAsync(manager, "a");
        clock.Advance(TimeSpan.FromMinutes(10));
        _ = await manager.CloseIdleAsync(TimeSpan.FromMinutes(5), Token);

        Assert.Equal(1, await UseAsync(manager, "b", "bob@vinette.test"));
    }

    [Fact]
    public async Task A_Hundred_Parallel_Requests_Over_A_Small_Limit_Never_Exceed_It()
    {
        var factory = new FakeFactory();
        await using var manager = Manager(factory, perUser: 100, total: 3, waitMs: 30_000);
        var open = 0;
        var peak = 0;

        await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(
            () => manager.ExecuteAsync<int>(
                Credentials($"s{i}", $"user{i}@vinette.test"),
                async (unused, token) =>
                {
                    var now = Interlocked.Increment(ref open);
                    lock (factory)
                    {
                        peak = Math.Max(peak, now);
                    }

                    await Task.Delay(5, token);
                    _ = Interlocked.Decrement(ref open); // the result is not needed

                    // The place is held until the connection closes, so close it to let the next session in.
                    return 0;
                },
                Token)
                .ContinueWith(_ => manager.ReleaseAsync($"s{i}", Token), Token).Unwrap(), Token)));

        Assert.True(peak <= 3, $"{peak} connections were in use at once");
    }

    [Fact]
    public async Task The_Shared_Limit_Holds_Across_Instances_And_A_Closed_Connection_Gives_Its_Place_Back()
    {
        var count = new CountedPermits();
        var factory = new FakeFactory();
        await using var first = SharedManager(factory, count, total: 2);
        await using var second = SharedManager(factory, count, total: 2);
        await UseAsync(first, "a", "alice@vinette.test");
        await UseAsync(second, "b", "bob@vinette.test");

        await Assert.ThrowsAsync<MailBusyException>(() => UseAsync(first, "c", "carol@vinette.test")); // its own limit is far from reached

        await second.ReleaseAsync("b", Token);
        Assert.Equal(1, await UseAsync(first, "c", "carol@vinette.test"));
        Assert.Equal(2, count.Taken);
    }

    [Fact]
    public async Task With_The_Shared_Count_Away_No_New_Connection_Opens_But_An_Open_One_Keeps_Working()
    {
        var count = new CountedPermits();
        var factory = new FakeFactory();
        await using var manager = SharedManager(factory, count, total: 10);
        await UseAsync(manager, "a", "alice@vinette.test");
        count.Away = true;

        var busy = await Assert.ThrowsAsync<MailBusyException>(() => UseAsync(manager, "b", "bob@vinette.test"));

        Assert.True(busy.RetryAfter > TimeSpan.Zero);
        Assert.Equal(1, await UseAsync(manager, "a", "alice@vinette.test"));
        Assert.Equal(1, factory.Opened);
        count.Away = false;
        Assert.Equal(1, await UseAsync(manager, "b", "bob@vinette.test")); // its own places were given back
    }

    [Fact]
    public async Task A_Failed_Open_Gives_The_Shared_Place_Back()
    {
        var count = new CountedPermits();
        var factory = new FakeFactory { FailWith = new MailUnavailableException("down") };
        await using var manager = SharedManager(factory, count, total: 1);

        await Assert.ThrowsAsync<MailUnavailableException>(() => UseAsync(manager, "a"));

        Assert.Equal(0, count.Taken);
    }

    [Fact]
    public async Task A_Waiting_Request_Gets_A_Shared_Place_When_Another_Instance_Frees_One()
    {
        var count = new CountedPermits();
        var factory = new FakeFactory();
        await using var first = SharedManager(factory, count, total: 1, waitMs: 5000);
        await using var second = SharedManager(factory, count, total: 1, waitMs: 5000);
        await UseAsync(first, "a", "alice@vinette.test");

        var waiting = UseAsync(second, "b", "bob@vinette.test");
        await Task.Delay(150, Token);
        Assert.False(waiting.IsCompleted);
        await first.ReleaseAsync("a", Token);

        Assert.Equal(1, await waiting);
    }
}
