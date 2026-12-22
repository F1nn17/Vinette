using MailKit;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Snooze and reminders: moving messages to the snooze folder and waking them.</summary>
internal sealed partial class ImapMailSession
{
    public async Task<IReadOnlyList<MessageId>> SnoozeMessagesAsync(IReadOnlyList<MessageId> ids, DateTimeOffset until, ISnoozeSchedule schedule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var (source, present) = await OpenBatchAsync(ids, cancellationToken).ConfigureAwait(false);
        if (present.Count == 0)
        {
            return [];
        }

        var target = await EnsureSnoozeFolderAsync(cancellationToken).ConfigureAwait(false);

        // The time is kept under the Message-ID, which is the same before and after the move, and not in the name of a keyword: a keyword for every time
        // would fill the keyword vocabulary of the folders, which some servers limit (VNT-22). A message without a Message-ID gets the older keyword with its time.
        var summaries = await source.FetchAsync(present, MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope, cancellationToken).ConfigureAwait(false);
        var entries = new List<SnoozeEntry>();
        var legacy = new List<UniqueId>();
        foreach (var summary in summaries)
        {
            if (!SnoozeNames.CanKeepUnder(summary.Envelope?.MessageId))
            {
                legacy.Add(summary.UniqueId); // no Message-ID, or one the settings cannot keep (too long): the time goes into the keyword (VNT-23)
            }
            else
            {
                entries.Add(new SnoozeEntry(SnoozeKind.Wake, SnoozeNames.Folder, summary.Envelope.MessageId, until));
            }
        }

        // The time goes in first: a message that is in the folder with the keyword but without a time is brought back as lost.
        await schedule.AddAsync(entries, cancellationToken).ConfigureAwait(false);
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SnoozeNames.WakeMark };
        var legacyKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SnoozeNames.WakeKeyword(until) };

        // The keyword goes on before the move: it travels with the message, so a server that does not say the new UID (no UIDPLUS) cannot lose it.
        try
        {
            await source.AddFlagsAsync(present, MessageFlags.None, keywords, silent: true, cancellationToken).ConfigureAwait(false);
            if (legacy.Count > 0)
            {
                await source.AddFlagsAsync(legacy, MessageFlags.None, legacyKeywords, silent: true, cancellationToken).ConfigureAwait(false);
            }

            _ = await MoveMessagesAsync([.. present.Select(u => new MessageId(ids[0].Folder, ids[0].UidValidity, u.Id))], target, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await source.RemoveFlagsAsync(present, MessageFlags.None, keywords, silent: true, CancellationToken.None).ConfigureAwait(false);
            if (legacy.Count > 0)
            {
                await source.RemoveFlagsAsync(legacy, MessageFlags.None, legacyKeywords, silent: true, CancellationToken.None).ConfigureAwait(false);
            }

            await schedule.RemoveAsync(entries, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return [.. present.Select(u => new MessageId(ids[0].Folder, ids[0].UidValidity, u.Id))];
    }

    private async Task<string> EnsureSnoozeFolderAsync(CancellationToken cancellationToken)
    {
        var known = await ListFoldersAsync(includeShared: false, cancellationToken).ConfigureAwait(false);
        return known.FirstOrDefault(f => string.Equals(f.Path, SnoozeNames.Folder, StringComparison.OrdinalIgnoreCase))?.Path
            ?? await CreateFolderAsync(null, SnoozeNames.Folder, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetReminderAsync(MessageId id, DateTimeOffset at, ISnoozeSchedule schedule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var (folder, uidValidity) = await OpenAsync(id.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var uid = new UniqueId(id.Uid);
        _ = await FlagsOfAsync(folder, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        var summary = (await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SnoozeNames.RemindMark };
        if (!SnoozeNames.CanKeepUnder(summary?.Envelope?.MessageId))
        {
            keywords.Add(SnoozeNames.RemindKeyword(at)); // nothing to keep the time under (no Message-ID, or one that is too long): the older way
        }
        else
        {
            // The time first, then the mark: a mark that is found without a time is a leftover (VNT-22).
            await schedule.AddAsync([new SnoozeEntry(SnoozeKind.Remind, id.Folder, summary.Envelope.MessageId, at)], cancellationToken).ConfigureAwait(false);
        }

        await folder.AddFlagsAsync(uid, MessageFlags.None, keywords, silent: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WakeResult> WakeDueAsync(string ownAddress, string? sentFolder, DateTimeOffset now, ISnoozeSchedule schedule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var woken = await WakeSnoozedAsync(now, schedule, cancellationToken).ConfigureAwait(false);
        var reminded = sentFolder is null ? 0 : await RemindUnansweredAsync(ownAddress, sentFolder, now, schedule, cancellationToken).ConfigureAwait(false);
        return new WakeResult(woken, reminded);
    }

    private async Task<int> WakeSnoozedAsync(DateTimeOffset now, ISnoozeSchedule schedule, CancellationToken cancellationToken)
    {
        var known = await ListFoldersAsync(includeShared: false, cancellationToken).ConfigureAwait(false);
        if (!known.Any(f => string.Equals(f.Path, SnoozeNames.Folder, StringComparison.OrdinalIgnoreCase)))
        {
            // Nothing was ever postponed (or the folder is gone): times that are left have nothing to bring back.
            await schedule.RemoveAsync([.. (await schedule.ListAsync(cancellationToken).ConfigureAwait(false)).Where(e => e.Kind == SnoozeKind.Wake)], cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var (folder, validity) = await OpenAsync(SnoozeNames.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        var found = await folder.FetchAsync(new UniqueIdRange(UniqueId.MinValue, UniqueId.MaxValue), MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope, cancellationToken).ConfigureAwait(false);

        // The times are read after the folder: a message another instance has just postponed has its time kept already (it goes in before the move).
        var wakeEntries = (await schedule.ListAsync(cancellationToken).ConfigureAwait(false)).Where(e => e.Kind == SnoozeKind.Wake).ToList();
        var timeOf = wakeEntries.GroupBy(e => e.MessageId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(e => e.At), StringComparer.Ordinal);
        var due = new List<(UniqueId Uid, string? MessageId, List<string> Keywords)>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in found)
        {
            var messageId = message.Envelope?.MessageId;
            if (!string.IsNullOrEmpty(messageId))
            {
                present.Add(messageId);
            }

            var legacy = message.Keywords.Where(k => SnoozeNames.TimeOf(k, SnoozeNames.WakePrefix) is not null).ToList();
            var marked = legacy.Count > 0 || message.Keywords.Contains(SnoozeNames.WakeMark, StringComparer.OrdinalIgnoreCase);
            if (!marked)
            {
                continue; // not put here by Vinette: left alone
            }

            // The time: the older keyword, else the one kept under the Message-ID. A message with the keyword and no time at all is lost: it comes back now.
            DateTimeOffset? at = legacy.Count > 0
                ? legacy.Min(k => SnoozeNames.TimeOf(k, SnoozeNames.WakePrefix)!.Value)
                : !string.IsNullOrEmpty(messageId) && timeOf.TryGetValue(messageId, out var kept) ? kept : null;
            if (at is null || at <= now)
            {
                due.Add((message.UniqueId, messageId, [.. message.Keywords.Where(k => k.Equals(SnoozeNames.WakeMark, StringComparison.OrdinalIgnoreCase) || SnoozeNames.TimeOf(k, SnoozeNames.WakePrefix) is not null)]));
            }
        }

        // Times whose message is no longer here (taken out by hand, or brought back by another instance) are forgotten once they are due.
        var gone = wakeEntries.Where(e => e.At <= now && !present.Contains(e.MessageId)).ToList();
        if (gone.Count > 0)
        {
            await schedule.RemoveAsync(gone, cancellationToken).ConfigureAwait(false);
        }

        if (due.Count == 0)
        {
            return 0;
        }

        var ids = due.Select(m => new MessageId(SnoozeNames.Folder, validity, m.Uid.Id)).ToList();
        IReadOnlyList<MovedMessage> moved;
        try
        {
            moved = await MoveMessagesAsync(ids, "INBOX", cancellationToken).ConfigureAwait(false);
        }
        catch (MailMessageNotFoundException)
        {
            return 0; // another instance was quicker
        }

        var (inbox, inboxValidity) = await OpenAsync("INBOX", cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        var arrived = moved.Where(m => m.To is { } to && to.UidValidity == inboxValidity).Select(m => new UniqueId(m.To!.Value.Uid)).ToList();
        if (arrived.Count > 0)
        {
            // Back as new mail: unread, and the keyword is no longer on it.
            await inbox.RemoveFlagsAsync(arrived, MessageFlags.Seen, silent: true, cancellationToken).ConfigureAwait(false);
            await inbox.RemoveFlagsAsync(arrived, MessageFlags.None, due.SelectMany(m => m.Keywords).ToHashSet(StringComparer.OrdinalIgnoreCase), silent: true, cancellationToken).ConfigureAwait(false);
        }

        await schedule.RemoveAsync([.. due.Where(m => m.MessageId is not null).Select(m => new SnoozeEntry(SnoozeKind.Wake, SnoozeNames.Folder, m.MessageId!, now))], cancellationToken).ConfigureAwait(false);
        return moved.Count;
    }

    private async Task<int> RemindUnansweredAsync(string ownAddress, string sentFolder, DateTimeOffset now, ISnoozeSchedule schedule, CancellationToken cancellationToken)
    {
        var (folder, validity) = await OpenAsync(sentFolder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        var marked = await folder.SearchAsync(SearchQuery.HasKeyword(SnoozeNames.RemindMark), cancellationToken).ConfigureAwait(false);
        var remindEntries = (await schedule.ListAsync(cancellationToken).ConfigureAwait(false)).Where(e => e.Kind == SnoozeKind.Remind && string.Equals(e.Folder, sentFolder, StringComparison.Ordinal)).ToList();
        var summaries = marked.Count == 0 ? [] : await folder.FetchAsync(marked, SummaryItems, cancellationToken).ConfigureAwait(false);
        var timeOf = remindEntries.GroupBy(e => e.MessageId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(e => e.At), StringComparer.Ordinal);

        // Times whose message has no mark any more (it was deleted, or the mark did not go on) are forgotten once they are due.
        var markedIds = summaries.Select(s => s.Envelope?.MessageId).Where(i => !string.IsNullOrEmpty(i)).ToHashSet(StringComparer.Ordinal);
        var gone = remindEntries.Where(e => e.At <= now && !markedIds.Contains(e.MessageId)).ToList();
        if (gone.Count > 0)
        {
            await schedule.RemoveAsync(gone, cancellationToken).ConfigureAwait(false);
        }

        var reminded = 0;
        foreach (var summary in summaries)
        {
            var messageId = summary.Envelope?.MessageId;
            var legacy = summary.Keywords.Select(k => SnoozeNames.TimeOf(k, SnoozeNames.RemindPrefix)).Where(t => t is not null).Select(t => t!.Value).ToList();
            DateTimeOffset? at = legacy.Count > 0 ? legacy.Min() : !string.IsNullOrEmpty(messageId) && timeOf.TryGetValue(messageId, out var kept) ? kept : null;
            if (at is null)
            {
                continue; // a mark without a time (the time is put in before the mark, so this is a leftover): nothing to do with it yet
            }

            if (at > now)
            {
                continue;
            }

            var item = ToSummary(sentFolder, validity, summary);
            var conversation = await GetConversationAsync(item.Id, cancellationToken).ConfigureAwait(false);
            var answered = conversation.Items.Any(i =>
                i.Date > item.Date
                && i.Id != item.Id
                && !string.Equals(i.From?.Address, ownAddress, StringComparison.OrdinalIgnoreCase)
                && (item.ThreadKey.Length == 0 || i.ThreadKey == item.ThreadKey));

            // The conversation was looked for in other folders: the sent folder is opened for writing again.
            (folder, _) = await OpenAsync(sentFolder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);

            // The mark is taken off first: another instance that comes later finds nothing to do, and a failure below does not repeat the reminder.
            var keywords = summary.Keywords.Where(k => k == SnoozeNames.RemindMark || SnoozeNames.TimeOf(k, SnoozeNames.RemindPrefix) is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
            await folder.RemoveFlagsAsync(summary.UniqueId, MessageFlags.None, keywords, silent: true, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(messageId))
            {
                await schedule.RemoveAsync([new SnoozeEntry(SnoozeKind.Remind, sentFolder, messageId, at.Value)], cancellationToken).ConfigureAwait(false);
            }

            if (answered)
            {
                continue;
            }

            var copy = await folder.CopyToAsync(summary.UniqueId, client.Inbox, cancellationToken).ConfigureAwait(false);
            if (copy is { } where)
            {
                var (inbox, _) = await OpenAsync("INBOX", cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
                await inbox.RemoveFlagsAsync(where, MessageFlags.Seen, silent: true, cancellationToken).ConfigureAwait(false);
                await inbox.AddFlagsAsync(where, MessageFlags.Flagged, silent: true, cancellationToken).ConfigureAwait(false);
            }

            reminded++;
        }

        return reminded;
    }
}
