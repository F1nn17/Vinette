using MailKit.Net.Imap;
using MailKit.Security;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// The watch of a mailbox (VIN-081, VIN-286, VIN-337) against a scripted server, so that it is covered without a mail server: what is
/// reported while watching, what is caught up after a gap, and the look at the other chosen folders. Real Dovecot: the integration tests.
/// </summary>
public sealed class MailboxWatchScriptedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Watching : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        private readonly List<MailboxEvent> events = [];
        private ImapMailSession? session;
        private Task? run;
        private bool failureSeen;

        public static async Task<Watching> StartAsync(WatchImapServer server, MailboxWatchState state, DeltaSync mode = DeltaSync.Full)
        {
            var client = new ImapClient();
            await client.ConnectAsync("127.0.0.1", server.Port, SecureSocketOptions.None, Token);
            await client.AuthenticateAsync("alice@vinette.test", Guid.NewGuid().ToString("N"), Token);
            var watching = new Watching
            {
                session = new ImapMailSession(client) { PollInterval = TimeSpan.FromMilliseconds(20), NoticeDelay = TimeSpan.FromMilliseconds(10), DeltaSyncMode = mode },
            };
            watching.run = watching.session.WatchInboxAsync(
                change =>
                {
                    lock (watching.events)
                    {
                        watching.events.Add(change);
                    }

                    return ValueTask.CompletedTask;
                },
                TimeSpan.FromMinutes(1),
                state,
                watching.stop.Token);
            return watching;
        }

        public IReadOnlyList<MailboxEvent> Events
        {
            get
            {
                lock (events)
                {
                    return [.. events];
                }
            }
        }

        public IReadOnlyList<T> Of<T>()
            where T : MailboxEvent => [.. Events.OfType<T>()];

        /// <summary>Waits for the condition; a watch that fails ends the wait with its failure.</summary>
        public async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!condition())
            {
                if (run!.IsCompleted)
                {
                    failureSeen = true;
                    await run;
                    Assert.Fail("The watch ended.");
                }

                Assert.True(DateTime.UtcNow < deadline, "Waited too long. Seen: " + string.Join("; ", Events));
                await Task.Delay(10, Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try
            {
                if (!failureSeen)
                {
                    await run!;
                }
            }
            catch (OperationCanceledException)
            {
                // the way a watch ends
            }

            await session!.DisposeAsync();
            stop.Dispose();
        }
    }

    private static int Looks(WatchImapServer server, string command) => server.Commands.Count(c => c.StartsWith(command, StringComparison.Ordinal));

    [Theory]
    [InlineData("")]
    [InlineData("IDLE")]
    public async Task What_Happens_To_The_Inbox_While_It_Is_Watched_Is_Reported(string capabilities)
    {
        await using var server = new WatchImapServer(capabilities);
        var first = server.Deliver("INBOX");
        var second = server.Deliver("INBOX");
        var state = new MailboxWatchState();
        await using var watch = await Watching.StartAsync(server, state);
        await watch.UntilAsync(() => state.Known);
        Assert.Empty(watch.Events); // what is there already is not news

        var third = server.Deliver("INBOX");
        await watch.UntilAsync(() => watch.Of<FolderCountersChanged>().Count == 1);
        Assert.Equal(third, Assert.Single(watch.Of<MessageArrived>()).Message.Id.Uid);
        Assert.Equal((3, 3), (state.Total, state.Unread));

        server.MarkSeen("INBOX", first);
        await watch.UntilAsync(() => watch.Of<MessageMarksChanged>().Count == 1);
        server.MarkSeen("INBOX", second, byPositionOnly: true);
        await watch.UntilAsync(() => watch.Of<MessageMarksChanged>().Count == 2);
        Assert.Equal([first, second], watch.Of<MessageMarksChanged>().Select(m => m.Id.Uid));
        Assert.All(watch.Of<MessageMarksChanged>(), m => Assert.True(m.Seen));

        server.Expunge("INBOX", third);
        await watch.UntilAsync(() => watch.Of<MessagesRemoved>().Count == 1);
        await watch.UntilAsync(() => state.Total == 2);
        Assert.Empty(watch.Of<FolderStale>());
    }

    [Fact]
    public async Task A_Burst_Larger_Than_What_Is_Reported_One_By_One_Calls_The_Inbox_Stale()
    {
        await using var server = new WatchImapServer(string.Empty);
        var state = new MailboxWatchState();
        await using var watch = await Watching.StartAsync(server, state);
        await watch.UntilAsync(() => state.Known);

        for (var i = 0; i < ImapMailSession.MaxArrivalsReported + 3; i++)
        {
            _ = server.Deliver("INBOX");
        }

        await watch.UntilAsync(() => state.LastUid == ImapMailSession.MaxArrivalsReported + 3);
        await watch.UntilAsync(() => watch.Of<FolderStale>().Count > 0);
        Assert.True(watch.Of<MessageArrived>().Count <= ImapMailSession.MaxArrivalsReported + 3);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("CONDSTORE", false)]
    [InlineData("CONDSTORE QRESYNC ENABLE", false)]
    [InlineData("CONDSTORE QRESYNC ENABLE", true)]
    public async Task What_Happened_While_Nobody_Watched_Is_Caught_Up(string capabilities, bool condStoreOnly)
    {
        var mode = condStoreOnly ? DeltaSync.CondStoreOnly : DeltaSync.Full;
        await using var server = new WatchImapServer(capabilities);
        var removed = server.Deliver("INBOX");
        var read = server.Deliver("INBOX");
        var state = new MailboxWatchState();
        await using (var before = await Watching.StartAsync(server, state, mode))
        {
            await before.UntilAsync(() => state.Known);
        }

        server.Expunge("INBOX", removed);
        server.MarkSeen("INBOX", read);
        var arrived = server.Deliver("INBOX");
        await using var watch = await Watching.StartAsync(server, state, mode);
        await watch.UntilAsync(() => watch.Of<MessageArrived>().Count == 1 && watch.Of<MessagesRemoved>().Count == 1);

        Assert.Equal(arrived, watch.Of<MessageArrived>()[0].Message.Id.Uid);
        Assert.Equal(1, watch.Of<MessagesRemoved>()[0].Count);
        // With no mod-sequences nothing says what else changed.
        Assert.Equal(capabilities.Length == 0, watch.Of<FolderStale>().Count == 1);
        Assert.Equal(capabilities.Length == 0 ? 0 : 1, watch.Of<MessageMarksChanged>().Count);
    }

    [Fact]
    public async Task An_Inbox_That_Was_Recreated_Carries_Nothing_Over()
    {
        await using var server = new WatchImapServer(string.Empty);
        var state = new MailboxWatchState { Known = true, UidValidity = 9, LastUid = 100 };
        await using var watch = await Watching.StartAsync(server, state);

        await watch.UntilAsync(() => watch.Of<FolderStale>().Count == 1);

        Assert.Equal(1u, state.UidValidity);
    }

    [Fact]
    public async Task An_Inbox_That_Cannot_Be_Opened_Ends_The_Watch()
    {
        await using var server = new WatchImapServer(string.Empty);
        server.Delete("INBOX");
        var state = new MailboxWatchState();
        await using var watch = await Watching.StartAsync(server, state);

        await Assert.ThrowsAsync<MailFolderNotFoundException>(() => watch.UntilAsync(() => state.Known));
    }

    private static MailboxWatchState Choosing(List<string> chosen) => new()
    {
        OtherFolders = _ =>
        {
            lock (chosen)
            {
                return ValueTask.FromResult<IReadOnlyList<string>>([.. chosen]);
            }
        },
        OtherFoldersEvery = TimeSpan.FromMilliseconds(30),
    };

    // Two whole looks at the folders have begun since now, so the first of them has been answered.
    private static Task AnotherLookAsync(Watching watch, WatchImapServer server)
    {
        var before = Looks(server, "STATUS Work");
        return watch.UntilAsync(() => Looks(server, "STATUS Work") >= before + 2);
    }

    [Theory]
    [InlineData("")]
    [InlineData("IDLE")]
    public async Task New_Unread_Mail_In_A_Chosen_Folder_Is_Reported_And_The_Inbox_Stays_Watched(string capabilities)
    {
        await using var server = new WatchImapServer(capabilities);
        _ = server.Create("Work");
        _ = server.Deliver("Work");
        var state = Choosing(["INBOX", "Work", "Gone"]);
        await using var watch = await Watching.StartAsync(server, state);
        await watch.UntilAsync(() => state.Others.ContainsKey("Work"));
        Assert.Empty(watch.Events); // the starting point
        Assert.DoesNotContain("Gone", state.Others.Keys);

        var uid = server.Deliver("Work");
        await watch.UntilAsync(() => watch.Of<MessageArrived>().Count == 1);

        var arrived = watch.Of<MessageArrived>()[0];
        Assert.Equal(("Work", uid), (arrived.Folder, arrived.Message.Id.Uid));
        Assert.Equal(("Work", 2, 2), watch.Of<FolderCountersChanged>().Select(c => (c.Folder, c.Total, c.Unread)).Single());

        // The inbox was selected again after the look into the other folder.
        _ = server.Deliver("INBOX");
        await watch.UntilAsync(() => watch.Of<MessageArrived>().Any(m => m.Folder == "INBOX"));
    }

    [Fact]
    public async Task Read_Mail_A_Large_Burst_And_A_Recreated_Folder_Are_Told_Apart()
    {
        await using var server = new WatchImapServer(string.Empty);
        _ = server.Create("Work");
        var chosen = new List<string> { "Work" };
        var state = Choosing(chosen);
        await using var watch = await Watching.StartAsync(server, state);
        await watch.UntilAsync(() => state.Others.ContainsKey("Work"));

        // Mail that is read already (a rule, another program): the counters move, nothing is announced.
        _ = server.Deliver("Work", seen: true);
        await watch.UntilAsync(() => watch.Of<FolderCountersChanged>().Count == 1);
        await AnotherLookAsync(watch, server);
        Assert.Empty(watch.Of<MessageArrived>());

        for (var i = 0; i < ImapMailSession.MaxArrivalsReported + 2; i++)
        {
            _ = server.Deliver("Work");
        }

        await watch.UntilAsync(() => watch.Of<FolderStale>().Any(s => s.Folder == "Work"));
        Assert.InRange(watch.Of<MessageArrived>().Count, 1, ImapMailSession.MaxArrivalsReported + 2);

        // Another folder under the same name: a new starting point.
        await AnotherLookAsync(watch, server);
        var before = watch.Events.Count;
        server.Create("Work", uidValidity: 2).UidNext = 500;
        await watch.UntilAsync(() => state.Others.TryGetValue("Work", out var at) && at.UidValidity == 2);
        await AnotherLookAsync(watch, server);
        Assert.Equal(before, watch.Events.Count);

        // No longer chosen: forgotten, so that choosing it again starts afresh.
        lock (chosen)
        {
            chosen.Clear();
        }

        await watch.UntilAsync(() => state.Others.Count == 0);
    }
}
