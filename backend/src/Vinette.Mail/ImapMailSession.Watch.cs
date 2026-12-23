using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Watching the inbox: IDLE or polling, catching up after a gap, and a look at the other chosen folders now and then.</summary>
internal sealed partial class ImapMailSession
{
    /// <summary>Which of the server's delta-sync extensions the watch of the inbox uses. Tests only: the others are pretended away.</summary>
    internal DeltaSync DeltaSyncMode { get; init; } = DeltaSync.Full;

    public async Task WatchInboxAsync(Func<MailboxEvent, ValueTask> onEvent, TimeSpan restartAfter, MailboxWatchState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onEvent);
        ArgumentNullException.ThrowIfNull(state);
        const string Path = "INBOX";
        var inbox = client.Inbox;

        // The notifications come on the thread that waits for the server (nothing else may be sent meanwhile): they are only
        // collected there. The first one ends the wait shortly (so that a burst is answered once), and the answer is made
        // between two waits, when the connection can be asked questions.
        var notices = new MailboxNotices();
        CancellationTokenSource? waiting = null;
        void Wake()
        {
            try
            {
                waiting?.CancelAfter(NoticeDelay);
            }
            catch (ObjectDisposedException)
            {
                // the wait has just ended
            }
        }

        void Count(object? sender, EventArgs e)
        {
            notices.CountChanged();
            Wake();
        }

        void Expunged(object? sender, MessageEventArgs e)
        {
            notices.Expunged();
            Wake();
        }

        void Vanished(object? sender, MessagesVanishedEventArgs e)
        {
            notices.Expunged(e.UniqueIds.Count);
            Wake();
        }

        void Flags(object? sender, MessageFlagsChangedEventArgs e)
        {
            notices.Flags(e.UniqueId?.Id, e.Index, e.Flags, e.Keywords);
            Wake();
        }

        // The handlers come first: with QRESYNC the server reports what changed while it opens the folder.
        inbox.CountChanged += Count;
        inbox.MessageExpunged += Expunged;
        inbox.MessagesVanished += Vanished;
        inbox.MessageFlagsChanged += Flags;
        try
        {
            var quickResync = DeltaSyncMode == DeltaSync.Full && client.Capabilities.Contains(ImapCapability.QuickResync);
            var condStore = quickResync || (DeltaSyncMode != DeltaSync.None && client.Capabilities.Contains(ImapCapability.CondStore));
            uint uidValidity = 0;
            uint lastUid = 0;
            var counters = (Total: 0, Unread: 0);
            var enabled = false;
            void Remember()
            {
                state.Known = true;
                state.UidValidity = uidValidity;
                state.HighestModSeq = condStore && inbox.HighestModSeq > 0 ? inbox.HighestModSeq : null;
                state.LastUid = lastUid;
                state.Total = counters.Total;
                state.Unread = counters.Unread;
            }

            // Selects the inbox and reports what happened to it since it was last looked at: at the start of a connection, and again after
            // another folder was opened on it.
            async Task SelectInboxAsync()
            {
                var resume = state.Known && quickResync && state.HighestModSeq is > 0;
                try
                {
                    if (quickResync && !enabled)
                    {
                        await client.EnableAsync(ImapFeatures.QuickResync, cancellationToken).ConfigureAwait(false);
                        enabled = true;
                    }

                    _ = resume
                        ? await inbox.OpenAsync(FolderAccess.ReadOnly, state.UidValidity, state.HighestModSeq!.Value, [], cancellationToken).ConfigureAwait(false)
                        : await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
                {
                    throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
                }

                uidValidity = (uint)inbox.UidValidity;
                lastUid = (await inbox.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false)).Select(u => u.Id).DefaultIfEmpty(0u).Max();
                counters = (inbox.Count, await UnreadAsync(inbox, cancellationToken).ConfigureAwait(false));
                if (state.Known && state.UidValidity == uidValidity)
                {
                    // What happened while nobody was looking, from what was known then.
                    (lastUid, counters) = await CatchUpAsync(inbox, uidValidity, state, notices.Take(), quickResync, condStore, lastUid, counters, onEvent, cancellationToken).ConfigureAwait(false);
                }
                else if (state.Known)
                {
                    await onEvent(new FolderStale(Path)).ConfigureAwait(false); // another folder under the same name: nothing carries over
                }

                Remember();
                _ = notices.Take(); // what was reported while the folder was being looked at is in the state just read
            }

            var otherChecked = 0L;
            async Task CheckOthersAsync()
            {
                if (await CheckOtherFoldersAsync(state, onEvent, cancellationToken).ConfigureAwait(false))
                {
                    await SelectInboxAsync().ConfigureAwait(false);
                }

                otherChecked = TimeProvider.System.GetTimestamp();
            }

            await SelectInboxAsync().ConfigureAwait(false);
            if (state.OtherFolders is not null)
            {
                await CheckOthersAsync().ConfigureAwait(false);
            }

            var idle = client.Capabilities.Contains(ImapCapability.Idle);

            while (!cancellationToken.IsCancellationRequested)
            {
                using var done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                done.CancelAfter(WaitFor(state, restartAfter, otherChecked));
                waiting = done;
                try
                {
                    if (idle)
                    {
                        await client.IdleAsync(done.Token, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        // No IDLE: a NOOP lets the server report what happened since the last one.
                        try
                        {
                            await Task.Delay(PollInterval, done.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // the restart time, a notice or the end of the watch
                        }

                        await client.NoOpAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    waiting = null;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var batch = notices.Take();
                if (!batch.IsEmpty)
                {
                    (lastUid, counters) = await AnswerAsync(inbox, uidValidity, batch, lastUid, counters, onEvent, cancellationToken).ConfigureAwait(false);
                    Remember(); // after each answer, so that a lost connection costs only what came after it
                    _ = notices.Take(); // what our own questions made the server say is already in the answer
                }

                if (state.OtherFolders is not null && TimeProvider.System.GetElapsedTime(otherChecked) >= state.OtherFoldersEvery)
                {
                    await CheckOthersAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            inbox.CountChanged -= Count;
            inbox.MessageExpunged -= Expunged;
            inbox.MessagesVanished -= Vanished;
            inbox.MessageFlagsChanged -= Flags;
        }
    }

    /// <summary>How long one wait for the inbox lasts: until the IDLE has to be renewed, or until the other folders are due.</summary>
    private static TimeSpan WaitFor(MailboxWatchState state, TimeSpan restartAfter, long otherChecked)
    {
        if (state.OtherFolders is null)
        {
            return restartAfter;
        }

        var due = state.OtherFoldersEvery - TimeProvider.System.GetElapsedTime(otherChecked);
        var shortest = TimeSpan.FromSeconds(1);
        return due >= restartAfter ? restartAfter : due > shortest ? due : shortest;
    }

    /// <summary>
    /// Asks the server where each of the other folders stands (<c>STATUS</c>: the inbox stays selected, no further connection is opened) and reports the
    /// unread messages that came since the last check. True when a folder had to be opened for that, so that the inbox has to be selected again.
    /// </summary>
    private async Task<bool> CheckOtherFoldersAsync(MailboxWatchState state, Func<MailboxEvent, ValueTask> onEvent, CancellationToken cancellationToken)
    {
        var paths = await state.OtherFolders!(cancellationToken).ConfigureAwait(false);
        foreach (var gone in state.Others.Keys.Except(paths, StringComparer.Ordinal).ToList())
        {
            _ = state.Others.Remove(gone); // no longer chosen: chosen again, it starts afresh
        }

        var grown = new List<(string Path, IMailFolder Folder, uint Since)>();
        foreach (var path in paths.Where(p => !IsInboxPath(p)))
        {
            IMailFolder folder;
            try
            {
                folder = await GetFolderAsync(path, cancellationToken).ConfigureAwait(false);
                await folder.StatusAsync(StatusItems.UidValidity | StatusItems.UidNext | StatusItems.Count | StatusItems.Unread, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException)
            {
                _ = state.Others.Remove(path); // deleted, renamed or closed to this user: nothing to say about it
                continue;
            }

            if (folder.UidNext is not { } next)
            {
                continue;
            }

            var now = new FolderPosition((uint)folder.UidValidity, next.Id, folder.Count, folder.Unread);
            var known = state.Others.TryGetValue(path, out var was) && was.UidValidity == now.UidValidity;
            state.Others[path] = now;
            if (!known)
            {
                continue; // the starting point: what is there already is not news
            }

            if (now.UidNext > was.UidNext)
            {
                grown.Add((path, folder, was.UidNext));
            }

            if ((now.Total, now.Unread) != (was.Total, was.Unread))
            {
                await onEvent(new FolderCountersChanged(path, now.Total, now.Unread)).ConfigureAwait(false);
            }
        }

        foreach (var (path, folder, since) in grown)
        {
            try
            {
                _ = await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
            {
                continue;
            }

            var range = new UniqueIdRange(new UniqueId(since), UniqueId.MaxValue);
            var arrived = (await folder.SearchAsync(SearchQuery.Uids(range).And(SearchQuery.NotSeen), cancellationToken).ConfigureAwait(false))
                .Select(u => u.Id).Where(u => u >= since).Order().ToList();
            if (arrived.Count == 0)
            {
                continue;
            }

            var reported = arrived.TakeLast(MaxArrivalsReported).Select(u => new UniqueId(u)).ToList();
            var fetched = await folder.FetchAsync(reported, SummaryItems, cancellationToken).ConfigureAwait(false);
            foreach (var message in fetched.OrderBy(m => m.UniqueId.Id))
            {
                await onEvent(new MessageArrived(path, ToSummary(path, (uint)folder.UidValidity, message))).ConfigureAwait(false);
            }

            if (arrived.Count > reported.Count)
            {
                await onEvent(new FolderStale(path)).ConfigureAwait(false);
            }
        }

        return grown.Count > 0;
    }

    /// <summary>The most arrivals of one burst that are reported one by one; more than that make the folder "stale".</summary>
    internal const int MaxArrivalsReported = 20;

    /// <summary>After the first notice the wait goes on this long, so that a burst of notices is answered together.</summary>
    internal TimeSpan NoticeDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// What happened to the inbox while nobody watched it, found out from what the last watch knew, and reported like any change.
    /// With QRESYNC the server itself says which messages vanished and which changed (the notices collected while opening the
    /// folder); with CONDSTORE it says which changed (<c>CHANGEDSINCE</c>) and the removals are counted; with neither, arrivals
    /// are found by UID and counted, and the folder is called stale, since nothing says what else changed.
    /// </summary>
    private static async Task<(uint LastUid, (int Total, int Unread) Counters)> CatchUpAsync(
        IMailFolder inbox,
        uint uidValidity,
        MailboxWatchState was,
        NoticeBatch collected,
        bool quickResync,
        bool condStore,
        uint lastUid,
        (int Total, int Unread) counters,
        Func<MailboxEvent, ValueTask> onEvent,
        CancellationToken cancellationToken)
    {
        var expunged = collected.Expunged;
        var marks = new Dictionary<uint, MessageMarks>(collected.Marks);
        var stale = collected.MarksByPosition.Count > 0;
        // The folder as it was left: what is above the last UID known then has arrived since.
        var arrived = (await inbox.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(was.LastUid + 1), UniqueId.MaxValue)), cancellationToken).ConfigureAwait(false))
            .Select(u => u.Id).Count(u => u > was.LastUid);
        if (!quickResync)
        {
            expunged = Math.Max(0, was.Total + arrived - inbox.Count); // nobody says which: the count says how many
            if (condStore && was.HighestModSeq is > 0)
            {
                var changed = await inbox.FetchAsync(new UniqueIdRange(UniqueId.MinValue, UniqueId.MaxValue), was.HighestModSeq.Value, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken).ConfigureAwait(false);
                foreach (var summary in changed.Where(m => m.UniqueId.Id <= was.LastUid)) // the new ones come as arrivals
                {
                    marks[summary.UniqueId.Id] = new MessageMarks(summary.Flags ?? MessageFlags.None, [.. summary.Keywords]);
                }
            }
            else
            {
                stale = true;
            }
        }

        // Positions carry no meaning across connections; only the UIDs the server named count.
        var batch = new NoticeBatch(CountChanged: true, expunged, marks.Where(m => m.Key <= was.LastUid).ToDictionary(m => m.Key, m => m.Value), new Dictionary<int, MessageMarks>(), stale);
        return await AnswerAsync(inbox, uidValidity, batch, was.LastUid, (was.Total, was.Unread), onEvent, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(uint LastUid, (int Total, int Unread) Counters)> AnswerAsync(
        IMailFolder inbox,
        uint uidValidity,
        NoticeBatch batch,
        uint lastUid,
        (int Total, int Unread) counters,
        Func<MailboxEvent, ValueTask> onEvent,
        CancellationToken cancellationToken)
    {
        const string Path = "INBOX";
        var events = new List<MailboxEvent>();
        if (batch.Expunged > 0)
        {
            events.Add(new MessagesRemoved(Path, batch.Expunged));
        }

        if (batch.CountChanged)
        {
            var range = new UniqueIdRange(new UniqueId(lastUid + 1), UniqueId.MaxValue);
            // "4:*" also matches the last message when it is below 4 (an IMAP rule): only the really new ones count.
            var arrived = (await inbox.SearchAsync(SearchQuery.Uids(range), cancellationToken).ConfigureAwait(false)).Select(u => u.Id).Where(u => u > lastUid).Order().ToList();
            if (arrived.Count > 0)
            {
                var reported = arrived.TakeLast(MaxArrivalsReported).Select(u => new UniqueId(u)).ToList();
                var fetched = await inbox.FetchAsync(reported, SummaryItems, cancellationToken).ConfigureAwait(false);
                events.AddRange(fetched.OrderBy(m => m.UniqueId.Id).Select(m => new MessageArrived(Path, ToSummary(Path, uidValidity, m))));
                if (arrived.Count > reported.Count)
                {
                    events.Add(new FolderStale(Path));
                }

                lastUid = arrived[^1];
            }
        }

        // Marks the server named by position only: the UID is looked up, which holds only while nothing was removed (positions shift).
        var marked = new Dictionary<uint, MessageMarks>(batch.Marks);
        var unnamed = batch.Stale;
        if (batch.MarksByPosition.Count > 0)
        {
            if (batch.Expunged > 0 || batch.MarksByPosition.Keys.Any(i => i < 0 || i >= inbox.Count))
            {
                unnamed = true;
            }
            else
            {
                var found = await inbox.FetchAsync([.. batch.MarksByPosition.Keys], MessageSummaryItems.UniqueId, cancellationToken).ConfigureAwait(false);
                foreach (var summary in found)
                {
                    if (batch.MarksByPosition.TryGetValue(summary.Index, out var byPosition))
                    {
                        marked.TryAdd(summary.UniqueId.Id, byPosition);
                    }
                }
            }
        }

        foreach (var (uid, marks) in marked.OrderBy(m => m.Key))
        {
            events.Add(new MessageMarksChanged(
                Path,
                new MessageId(Path, uidValidity, uid),
                marks.Flags.HasFlag(MessageFlags.Seen),
                marks.Flags.HasFlag(MessageFlags.Flagged),
                marks.Flags.HasFlag(MessageFlags.Answered),
                LabelsOf(marks.Keywords)));
        }

        if (unnamed)
        {
            events.Add(new FolderStale(Path));
        }

        var now = (Total: inbox.Count, Unread: await UnreadAsync(inbox, cancellationToken).ConfigureAwait(false));
        if (now != counters)
        {
            events.Add(new FolderCountersChanged(Path, now.Total, now.Unread));
        }

        foreach (var change in events)
        {
            await onEvent(change).ConfigureAwait(false);
        }

        return (lastUid, now);
    }

    private static async Task<int> UnreadAsync(IMailFolder folder, CancellationToken cancellationToken) =>
        (await folder.SearchAsync(SearchQuery.NotSeen, cancellationToken).ConfigureAwait(false)).Count;

    /// <summary>How often a server without IDLE is asked what changed.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(30);
}
