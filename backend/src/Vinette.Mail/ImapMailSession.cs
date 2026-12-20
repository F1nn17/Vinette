using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>
/// One authenticated IMAP connection. Not thread-safe by design: the connection manager lets only one command run at a time.
/// </summary>
internal sealed class ImapMailSession(ImapClient client, bool previewExtension = true, long maxViewableBytes = MessageLimits.MaxViewableBytes) : IMailSession
{
    static ImapMailSession() => LegacyCharsets.Ensure();

    private bool PreviewExtension => previewExtension;

    /// <summary>Tests only: false moves messages by COPY, mark and expunge even if the server has MOVE.</summary>
    internal bool MoveExtension { get; init; } = true;

    /// <summary>VIN-228: list the folders of the "other users" and "shared" namespaces too (with the rights the user has on them).</summary>
    internal bool IncludeSharedNamespaces { get; init; }

    /// <summary>The most folders taken from the other namespaces: a server with thousands of shared folders must not slow the sidebar down.</summary>
    internal const int MaxSharedFolders = 200;

    public bool IsConnected => client.IsConnected && client.IsAuthenticated;

    public Task PingAsync(CancellationToken cancellationToken) => client.NoOpAsync(cancellationToken);

    public Task<IReadOnlyList<MailFolderInfo>> GetFoldersAsync(CancellationToken cancellationToken) => ListFoldersAsync(IncludeSharedNamespaces, cancellationToken);

    /// <summary>The folders; the other namespaces only where the sidebar wants them (the searches, snooze and the like work on the user's own mailbox).</summary>
    private async Task<IReadOnlyList<MailFolderInfo>> ListFoldersAsync(bool includeShared, CancellationToken cancellationToken)
    {
        // One LIST-STATUS round trip where the server has it; MailKit falls back to a STATUS per folder otherwise.
        var root = client.PersonalNamespaces.Count > 0
            ? client.PersonalNamespaces[0]
            : new FolderNamespace('/', string.Empty);
        var listed = await client.GetFoldersAsync(
            root,
            StatusItems.Count | StatusItems.Unread,
            subscribedOnly: false,
            cancellationToken).ConfigureAwait(false);
        var subscribed = (await client.GetFoldersAsync(root, StatusItems.None, subscribedOnly: true, cancellationToken).ConfigureAwait(false))
            .Select(f => f.FullName)
            .ToHashSet(StringComparer.Ordinal);

        var folders = new List<MailFolderInfo>(listed.Count + 1);
        var inbox = client.Inbox;
        if (listed.All(f => !IsInbox(f)))
        {
            // Some servers list the personal namespace without INBOX, which lives next to it.
            await inbox.StatusAsync(StatusItems.Count | StatusItems.Unread, cancellationToken).ConfigureAwait(false);
            folders.Add(Map(inbox, subscribed));
        }

        // A server may list what other namespaces hold under the personal root too (Dovecot with `list = children` shows "shared/owner/Team" there):
        // those folders are not the user's own, and with SharedMailboxes on they come, with their rights, from their own namespace below.
        var foreign = client.OtherNamespaces.Concat(client.SharedNamespaces).Select(n => n.Path.TrimEnd(n.DirectorySeparator)).Where(p => p.Length > 0).ToList();
        foreach (var folder in listed)
        {
            if (folder.Attributes.HasFlag(FolderAttributes.NonExistent) || IsInForeignNamespace(folder, foreign))
            {
                continue;
            }

            folders.Add(Map(folder, subscribed));
        }

        if (includeShared)
        {
            await AddSharedFoldersAsync(folders, cancellationToken).ConfigureAwait(false);
        }

        return folders;
    }

    /// <summary>
    /// The folders of the namespaces other than the user's own (RFC 2342), each with MYRIGHTS (RFC 4314) when the server has ACL. A namespace the server
    /// will not list is skipped: nothing is shared with the user then.
    /// </summary>
    private async Task AddSharedFoldersAsync(List<MailFolderInfo> folders, CancellationToken cancellationToken)
    {
        var scopes = new List<(FolderScope Scope, FolderNamespace Namespace)>();
        scopes.AddRange(client.OtherNamespaces.Select(n => (FolderScope.OtherUser, n)));
        scopes.AddRange(client.SharedNamespaces.Select(n => (FolderScope.Shared, n)));
        var hasAcl = client.Capabilities.Contains(ImapCapability.Acl);
        var added = 0;
        foreach (var (scope, ns) in scopes)
        {
            IList<IMailFolder> listed;
            HashSet<string> subscribed;
            try
            {
                listed = await client.GetFoldersAsync(ns, StatusItems.Count | StatusItems.Unread, subscribedOnly: false, cancellationToken).ConfigureAwait(false);
                subscribed = (await client.GetFoldersAsync(ns, StatusItems.None, subscribedOnly: true, cancellationToken).ConfigureAwait(false))
                    .Select(f => f.FullName)
                    .ToHashSet(StringComparer.Ordinal);
            }
            catch (CommandException)
            {
                continue;
            }

            foreach (var folder in listed)
            {
                if (folder.Attributes.HasFlag(FolderAttributes.NonExistent) || added >= MaxSharedFolders)
                {
                    continue;
                }

                string? rights = null;
                if (hasAcl)
                {
                    try
                    {
                        rights = (await folder.GetMyAccessRightsAsync(cancellationToken).ConfigureAwait(false)).ToString();
                    }
                    catch (CommandException)
                    {
                        rights = null; // not told: the server will decide on every command
                    }
                }

                var info = Map(folder, subscribed);
                // Another user's "Sent" is not the user's own. Such a folder is shown whenever it is listed: the user cannot subscribe to it (a namespace
                // with `subscriptions = no` has no subscriptions at all), and the sidebar shows only the subscribed folders.
                folders.Add(info with { Scope = scope, Rights = rights, Role = FolderRole.Other, Subscribed = true });
                added++;
            }
        }
    }

    public async Task<MessagePage> ListMessagesAsync(MessageListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (folder, uidValidity) = await OpenAsync(query.Folder, cancellationToken).ConfigureAwait(false);
        if (query.After is { } after && after.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(query.Folder, after.UidValidity, uidValidity);
        }

        if (query.Filter != MessageFilter.All || query.IsSearch)
        {
            return await ListFilteredAsync(folder, query, uidValidity, cancellationToken).ConfigureAwait(false);
        }

        var total = folder.Count;

        // The messages are in UID order, so the position of a UID among them is the number of messages up to it. Counting
        // them is one cheap search; with it the page is a plain range of sequence numbers, however large the folder is.
        var before = query.After is { } c ? await CountUpToAsync(folder, c.Uid, query.NewestFirst, cancellationToken).ConfigureAwait(false) : (int?)null;
        int first;
        int last; // 0-based, inclusive
        if (query.NewestFirst)
        {
            var end = before ?? total; // messages older than the cursor are 1..end
            last = end - 1;
            first = Math.Max(0, end - query.Limit);
        }
        else
        {
            first = before ?? 0; // messages up to the cursor are 1..before
            last = Math.Min(total, first + query.Limit) - 1;
        }

        var items = new List<MessageListItem>();
        if (last >= first && total > 0)
        {
            var wanted = query.IncludePreview ? SummaryItems | MessageSummaryItems.PreviewText : SummaryItems;
            if (!PreviewExtension)
            {
                client.Capabilities.Disable(ImapCapability.Preview); // test switch: use the fallback that reads the beginning of the body
            }

            var fetched = await folder.FetchAsync(first, last, wanted, cancellationToken).ConfigureAwait(false);
            IEnumerable<IMessageSummary> ordered = query.NewestFirst ? fetched.OrderByDescending(m => m.UniqueId.Id) : fetched.OrderBy(m => m.UniqueId.Id);

            // Mail may have been deleted between the count and the fetch: only what is really on the right side of the cursor.
            items.AddRange(ordered
                .Where(m => query.After is not { } a || (query.NewestFirst ? m.UniqueId.Id < a.Uid : m.UniqueId.Id > a.Uid))
                .Select(m => ToSummary(query.Folder, uidValidity, m)));
        }

        var hasMore = query.NewestFirst ? first > 0 : last + 1 < total;
        MessageCursor? next = hasMore && items.Count > 0 ? new MessageCursor(uidValidity, items[^1].Id.Uid) : null;
        return new MessagePage(uidValidity, items, next, total);
    }

    /// <summary>
    /// A filtered list: the server searches for the matching UIDs (one command, the answer is just numbers), the page is
    /// cut out of them by the cursor's UID, and only those messages are fetched. Deleted or newly arrived mail cannot shift
    /// a page, because the position is a UID and never an index.
    /// </summary>
    private async Task<MessagePage> ListFilteredAsync(IMailFolder folder, MessageListQuery query, uint uidValidity, CancellationToken cancellationToken)
    {
        var search = SearchFor(query, client.Capabilities.Contains(ImapCapability.FuzzySearch));
        var matching = (await folder.SearchAsync(search, cancellationToken).ConfigureAwait(false)).Select(u => u.Id).Order().ToList();

        IEnumerable<uint> candidates = matching;
        if (query.After is { } after)
        {
            candidates = query.NewestFirst ? matching.Where(u => u < after.Uid) : matching.Where(u => u > after.Uid);
        }

        var ordered = query.NewestFirst ? candidates.Reverse() : candidates;
        var left = ordered.ToList();
        var pageUids = left.Take(query.Limit).ToList();
        var items = new List<MessageListItem>(pageUids.Count);
        if (pageUids.Count > 0)
        {
            var wanted = query.IncludePreview ? SummaryItems | MessageSummaryItems.PreviewText : SummaryItems;
            if (!PreviewExtension)
            {
                client.Capabilities.Disable(ImapCapability.Preview);
            }

            var fetched = await folder.FetchAsync([.. pageUids.Select(u => new UniqueId(u))], wanted, cancellationToken).ConfigureAwait(false);
            IEnumerable<IMessageSummary> inOrder = query.NewestFirst ? fetched.OrderByDescending(m => m.UniqueId.Id) : fetched.OrderBy(m => m.UniqueId.Id);
            items.AddRange(inOrder.Select(m => ToSummary(query.Folder, uidValidity, m)));
        }

        MessageCursor? next = left.Count > pageUids.Count && items.Count > 0 ? new MessageCursor(uidValidity, items[^1].Id.Uid) : null;
        return new MessagePage(uidValidity, items, next, matching.Count);
    }

    /// <summary>
    /// The search command of a list: the filter (unread, flagged) and the words, all of which must hold. Every word is one criterion
    /// (or across the sender, subject and text). MailKit sends a word that is not plain ASCII as UTF-8, and the server decodes a message
    /// (its encoded subject, its charset) before it compares, so Cyrillic words are found whatever encoding the message came in.
    /// </summary>
    internal static SearchQuery SearchFor(MessageListQuery query, bool fuzzy = false)
    {
        var criteria = new List<SearchQuery>();
        switch (query.Filter)
        {
            case MessageFilter.Unread:
                criteria.Add(SearchQuery.NotSeen);
                break;
            case MessageFilter.Flagged:
                criteria.Add(SearchQuery.Flagged);
                break;
            default:
                break;
        }

        criteria.AddRange(WordsOf(query.Terms, query.Scope, fuzzy));
        return criteria.Count == 0 ? SearchQuery.All : criteria.Aggregate((a, b) => a.And(b));
    }

    /// <summary>
    /// One criterion for each word. With <paramref name="fuzzy"/> (the server has full-text search and says so: <c>SEARCH=FUZZY</c>, RFC 6203, VIN-222) the
    /// text of the message is searched by its index, which also finds other forms of a word; the sender and the subject are still compared as they are.
    /// </summary>
    private static IEnumerable<SearchQuery> WordsOf(IReadOnlyList<string>? terms, MessageSearchScope scope, bool fuzzy)
    {
        foreach (var term in terms ?? [])
        {
            SearchQuery body = SearchQuery.BodyContains(term);
            if (fuzzy)
            {
                body = SearchQuery.Fuzzy(body);
            }

            yield return scope switch
            {
                MessageSearchScope.From => SearchQuery.FromContains(term),
                MessageSearchScope.Subject => SearchQuery.SubjectContains(term),
                MessageSearchScope.Body => body,
                _ => SearchQuery.FromContains(term).Or(SearchQuery.SubjectContains(term)).Or(body),
            };
        }
    }

    /// <summary>The search command of a search across folders: every condition that is given must hold.</summary>
    internal static SearchQuery SearchFor(MessageSearchRequest request, bool fuzzy = false)
    {
        var criteria = new List<SearchQuery>();
        if (request.UnreadOnly)
        {
            criteria.Add(SearchQuery.NotSeen);
        }

        if (request.FlaggedOnly)
        {
            criteria.Add(SearchQuery.Flagged);
        }

        criteria.AddRange(WordsOf(request.Terms, request.Scope, fuzzy));
        if (!string.IsNullOrWhiteSpace(request.From))
        {
            criteria.Add(SearchQuery.FromContains(request.From.Trim()));
        }

        if (request.Since is { } since)
        {
            criteria.Add(SearchQuery.DeliveredAfter(since.ToDateTime(TimeOnly.MinValue))); // SINCE: that day included
        }

        if (request.Before is { } before)
        {
            criteria.Add(SearchQuery.DeliveredBefore(before.ToDateTime(TimeOnly.MinValue))); // BEFORE: that day excluded
        }

        if (request.MinSize is { } min && min > 0)
        {
            criteria.Add(SearchQuery.LargerThan(min - 1)); // LARGER is "more than"; the range is inclusive
        }

        if (request.MaxSize is { } max)
        {
            criteria.Add(SearchQuery.SmallerThan(max + 1));
        }

        return criteria.Count == 0 ? SearchQuery.All : criteria.Aggregate((a, b) => a.And(b));
    }

    public async Task<MessageSearchResult> SearchMessagesAsync(MessageSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var known = (await ListFoldersAsync(includeShared: false, cancellationToken).ConfigureAwait(false)).Where(f => f.CanContainMessages).ToList();
        var chosen = request.Folders is { Count: > 0 } wanted
            ? known.Where(f => wanted.Contains(f.Path, StringComparer.Ordinal)).ToList()
            : known.Where(f => f.Scope == FolderScope.Personal && f.Role is not (FolderRole.Trash or FolderRole.Junk)).ToList();
        var truncated = chosen.Count > MessageSearchRequest.MaxFolders;
        var search = SearchFor(request, client.Capabilities.Contains(ImapCapability.FuzzySearch));

        var found = new List<MessageListItem>();
        var searched = 0;
        foreach (var info in chosen.Take(MessageSearchRequest.MaxFolders))
        {
            if (clock.Elapsed > MessageSearchRequest.Budget)
            {
                truncated = true;
                break;
            }

            try
            {
                var (folder, uidValidity) = await OpenAsync(info.Path, cancellationToken).ConfigureAwait(false);
                var uids = (await folder.SearchAsync(search, cancellationToken).ConfigureAwait(false)).Select(u => u.Id).OrderDescending().ToList();
                searched++;
                if (uids.Count > MessageSearchRequest.PerFolderCandidates)
                {
                    truncated = true;
                    uids = uids.GetRange(0, MessageSearchRequest.PerFolderCandidates);
                }

                if (uids.Count == 0)
                {
                    continue;
                }

                var fetched = await folder.FetchAsync([.. uids.Select(u => new UniqueId(u))], SummaryItems, cancellationToken).ConfigureAwait(false);
                found.AddRange(fetched.Select(m => ToSummary(info.Path, uidValidity, m)).Where(i => !request.WithAttachment || i.HasAttachments));
            }
            catch (FolderNotFoundException)
            {
                truncated = true; // gone meanwhile: the answer is not complete
            }
        }

        var ordered = found.OrderByDescending(i => i.Date).ThenBy(i => i.Id.Folder, StringComparer.Ordinal).ThenByDescending(i => i.Id.Uid).ToList();
        return new MessageSearchResult(ordered.Take(request.Limit).ToList(), searched, truncated || ordered.Count > request.Limit);
    }

    /// <summary>Opens a folder read-only (nothing is marked as read by looking); a folder that is missing or is a container is "not found".</summary>
    private async Task<(IMailFolder Folder, uint UidValidity)> OpenAsync(string path, CancellationToken cancellationToken, FolderAccess access = FolderAccess.ReadOnly)
    {
        try
        {
            var folder = IsInboxPath(path) ? client.Inbox : await GetFolderAsync(path, cancellationToken).ConfigureAwait(false);
            _ = await folder.OpenAsync(access, cancellationToken).ConfigureAwait(false);
            return (folder, (uint)folder.UidValidity);
        }
        catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
        {
            // A missing folder and a folder that cannot be opened (a container) look the same to the caller.
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }
    }

    public async Task<MessageFlagState> UpdateFlagsAsync(MessageId id, MessageFlagChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (folder, uidValidity) = await OpenAsync(id.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var uid = new UniqueId(id.Uid);
        var before = await FlagsOfAsync(folder, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        await StoreAsync(folder, uid, MessageFlags.Seen, change.Seen, cancellationToken).ConfigureAwait(false);
        await StoreAsync(folder, uid, MessageFlags.Flagged, change.Flagged, cancellationToken).ConfigureAwait(false);

        var after = change.IsEmpty ? before : await FlagsOfAsync(folder, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        return new MessageFlagState(
            after.HasFlag(MessageFlags.Seen),
            after.HasFlag(MessageFlags.Flagged),
            after.HasFlag(MessageFlags.Answered),
            after.HasFlag(MessageFlags.Draft));
    }

    public async Task<MessageId?> MoveMessageAsync(MessageId id, string targetFolder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetFolder);
        var (source, uidValidity) = await OpenAsync(id.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        IMailFolder destination;
        try
        {
            destination = IsInboxPath(targetFolder) ? client.Inbox : await GetFolderAsync(targetFolder, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
        {
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }

        var uid = new UniqueId(id.Uid);
        _ = await FlagsOfAsync(source, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");

        UniqueId? moved;
        try
        {
            if (MoveExtension && client.Capabilities.Contains(ImapCapability.Move))
            {
                moved = await source.MoveToAsync(uid, destination, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // The copy comes first: if it fails nothing was changed. Only the one message is removed, never others that happen to be marked.
                moved = await source.CopyToAsync(uid, destination, cancellationToken).ConfigureAwait(false);
                await source.AddFlagsAsync(uid, MessageFlags.Deleted, silent: true, cancellationToken).ConfigureAwait(false);
                await source.ExpungeAsync([uid], cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FolderNotFoundException exception)
        {
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }

        return moved is { Validity: > 0 } where ? new MessageId(targetFolder, where.Validity, where.Id) : null;
    }

    public async Task<IReadOnlyList<MovedMessage>> MoveMessagesAsync(IReadOnlyList<MessageId> ids, string targetFolder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetFolder);
        var (source, present) = await OpenBatchAsync(ids, cancellationToken).ConfigureAwait(false);
        if (present.Count == 0)
        {
            return [];
        }

        IMailFolder destination;
        try
        {
            destination = IsInboxPath(targetFolder) ? client.Inbox : await GetFolderAsync(targetFolder, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
        {
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }

        UniqueIdMap map;
        try
        {
            if (MoveExtension && client.Capabilities.Contains(ImapCapability.Move))
            {
                map = await source.MoveToAsync(present, destination, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // As for one message: the copy first, then only these messages are marked and removed.
                map = await source.CopyToAsync(present, destination, cancellationToken).ConfigureAwait(false);
                await source.AddFlagsAsync(present, MessageFlags.Deleted, silent: true, cancellationToken).ConfigureAwait(false);
                await source.ExpungeAsync(present, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FolderNotFoundException exception)
        {
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }

        var folder = ids[0].Folder;
        var validity = ids[0].UidValidity;
        return [.. present.Select(uid => new MovedMessage(
            new MessageId(folder, validity, uid.Id),
            map.TryGetValue(uid, out var moved) && moved.Validity > 0 ? new MessageId(targetFolder, moved.Validity, moved.Id) : null))];
    }

    public async Task<IReadOnlyList<MessageId>> UpdateFlagsOfManyAsync(IReadOnlyList<MessageId> ids, MessageFlagChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var (folder, present) = await OpenBatchAsync(ids, cancellationToken).ConfigureAwait(false);
        if (present.Count > 0)
        {
            await StoreManyAsync(folder, present, MessageFlags.Seen, change.Seen, cancellationToken).ConfigureAwait(false);
            await StoreManyAsync(folder, present, MessageFlags.Flagged, change.Flagged, cancellationToken).ConfigureAwait(false);
        }

        return [.. present.Select(uid => new MessageId(ids[0].Folder, ids[0].UidValidity, uid.Id))];
    }

    /// <summary>Opens the folder of a batch for writing and finds which of its messages are still there (one search).</summary>
    private async Task<(IMailFolder Folder, IList<UniqueId> Present)> OpenBatchAsync(IReadOnlyList<MessageId> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (!MessageBatch.IsValid(ids, out var problem))
        {
            throw new ArgumentException(problem, nameof(ids));
        }

        var (folder, uidValidity) = await OpenAsync(ids[0].Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (ids[0].UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(ids[0].Folder, ids[0].UidValidity, uidValidity);
        }

        var wanted = ids.Select(i => new UniqueId(i.Uid)).ToList();
        var present = await folder.SearchAsync(SearchQuery.Uids(wanted), cancellationToken).ConfigureAwait(false);
        return (folder, present);
    }

    private static async Task StoreManyAsync(IMailFolder folder, IList<UniqueId> uids, MessageFlags flag, bool? wanted, CancellationToken cancellationToken)
    {
        if (wanted is true)
        {
            await folder.AddFlagsAsync(uids, flag, silent: true, cancellationToken).ConfigureAwait(false);
        }
        else if (wanted is false)
        {
            await folder.RemoveFlagsAsync(uids, flag, silent: true, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task DeleteMessagePermanentlyAsync(MessageId id, CancellationToken cancellationToken)
    {
        var (folder, uidValidity) = await OpenAsync(id.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var uid = new UniqueId(id.Uid);
        _ = await FlagsOfAsync(folder, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        await folder.AddFlagsAsync(uid, MessageFlags.Deleted, silent: true, cancellationToken).ConfigureAwait(false);
        await folder.ExpungeAsync([uid], cancellationToken).ConfigureAwait(false);
    }

    public async Task<MessageId?> AppendMessageAsync(string folderPath, ReadOnlyMemory<byte> message, bool seen, bool draft, DateTimeOffset sentAt, CancellationToken cancellationToken)
    {
        IMailFolder folder;
        try
        {
            folder = IsInboxPath(folderPath) ? client.Inbox : await GetFolderAsync(folderPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
        {
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }

        MimeKit.MimeMessage parsed;
        // No copy of the bytes when they are an array already (an import holds a mail of several MB at a time).
        using (var stream = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(message, out var segment) && segment.Array is { } array
            ? new MemoryStream(array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(message.ToArray(), writable: false))
        {
            parsed = await MimeKit.MimeMessage.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        UniqueId? uid;
        try
        {
            uid = await folder.AppendAsync(new AppendRequest(parsed, (seen ? MessageFlags.Seen : MessageFlags.None) | (draft ? MessageFlags.Draft : MessageFlags.None), sentAt), cancellationToken).ConfigureAwait(false);
        }
        catch (ImapCommandException exception) when (exception.Response == ImapCommandResponse.No)
        {
            // NO [TRYCREATE] and the like: the folder is not there (any more), or not usable.
            throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
        }

        if (uid is not { } appended)
        {
            return null;
        }

        // The id of a message names the folder's UIDVALIDITY too; the answer to APPEND may not carry it, so the folder is looked at.
        _ = await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
        return new MessageId(IsInboxPath(folderPath) ? "INBOX" : folderPath, (uint)folder.UidValidity, appended.Id);
    }

    public async Task<IReadOnlySet<string>?> ListMessageIdsAsync(string folderPath, int limit, CancellationToken cancellationToken)
    {
        var (folder, _) = await OpenAsync(folderPath, cancellationToken).ConfigureAwait(false);
        if (folder.Count > limit)
        {
            return null;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);

        // In chunks, so that a big folder is not one huge answer; only the envelope is asked for, never a body.
        const int chunk = 500;
        for (var first = 0; first < folder.Count; first += chunk)
        {
            var last = Math.Min(folder.Count, first + chunk) - 1;
            var fetched = await folder.FetchAsync(first, last, MessageSummaryItems.Envelope, cancellationToken).ConfigureAwait(false);
            foreach (var message in fetched)
            {
                if (message.Envelope?.MessageId?.Trim().Trim('<', '>') is { Length: > 0 } id)
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    public async Task<int> DeleteMessagesPermanentlyAsync(IReadOnlyList<MessageId> ids, CancellationToken cancellationToken)
    {
        var (folder, present) = await OpenBatchAsync(ids, cancellationToken).ConfigureAwait(false);
        if (present.Count == 0)
        {
            return 0;
        }

        await folder.AddFlagsAsync(present, MessageFlags.Deleted, silent: true, cancellationToken).ConfigureAwait(false);
        await folder.ExpungeAsync(present, cancellationToken).ConfigureAwait(false);
        return present.Count;
    }

    public async Task<int> EmptyFolderAsync(string folderPath, CancellationToken cancellationToken)
    {
        var (folder, _) = await OpenAsync(folderPath, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        var all = await folder.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false);
        if (all.Count == 0)
        {
            return 0;
        }

        await folder.AddFlagsAsync(all, MessageFlags.Deleted, silent: true, cancellationToken).ConfigureAwait(false);
        await folder.ExpungeAsync(all, cancellationToken).ConfigureAwait(false);
        return all.Count;
    }

    public async Task<string> CreateFolderAsync(string? parentPath, string name, CancellationToken cancellationToken)
    {
        var parent = await FolderForAsync(parentPath, cancellationToken).ConfigureAwait(false);
        await EnsureFreeAsync(parent, name, cancellationToken).ConfigureAwait(false);
        var made = await parent.CreateAsync(name, isMessageFolder: true, cancellationToken).ConfigureAwait(false)
            ?? throw new MailFolderNotFoundException("The server did not make the folder.");
        try
        {
            await made.SubscribeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ImapCommandException)
        {
            // a server without subscriptions lists every folder anyway
        }

        return made.FullName;
    }

    public async Task<string> MoveFolderAsync(string path, string? newParentPath, string newName, CancellationToken cancellationToken)
    {
        var folder = await FolderForAsync(path, cancellationToken).ConfigureAwait(false);
        var parent = await FolderForAsync(newParentPath, cancellationToken).ConfigureAwait(false);
        if (!(string.Equals(folder.Name, newName, StringComparison.Ordinal) && string.Equals(folder.ParentFolder?.FullName, parent.FullName, StringComparison.Ordinal)))
        {
            await EnsureFreeAsync(parent, newName, cancellationToken).ConfigureAwait(false);
        }

        if (folder.IsOpen)
        {
            await folder.CloseAsync(expunge: false, cancellationToken).ConfigureAwait(false);
        }

        // A server does not carry subscriptions over to the new name (RFC 3501 6.3.5), and a folder that is not subscribed disappears from the sidebar.
        var oldName = folder.FullName;
        var wasSubscribed = await SubscribedInsideAsync(oldName, folder.DirectorySeparator, cancellationToken).ConfigureAwait(false);
        await folder.RenameAsync(parent, newName, cancellationToken).ConfigureAwait(false);
        var renamedTo = folder.FullName;
        foreach (var name in wasSubscribed)
        {
            try
            {
                var moved = await GetFolderAsync(renamedTo + name[oldName.Length..], cancellationToken).ConfigureAwait(false);
                await moved.SubscribeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ImapCommandException or FolderNotFoundException)
            {
                // The folder stays listed by the server's own rules; not being subscribed is only a missing row in the sidebar, the user can show it again.
            }
        }

        return renamedTo;
    }

    /// <summary>The subscribed folders at <paramref name="root"/> and inside it (full names).</summary>
    private async Task<List<string>> SubscribedInsideAsync(string root, char separator, CancellationToken cancellationToken)
    {
        var ns = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace(separator, string.Empty);
        var subscribed = await client.GetFoldersAsync(ns, StatusItems.None, subscribedOnly: true, cancellationToken).ConfigureAwait(false);
        return [.. subscribed.Select(f => f.FullName).Where(n => string.Equals(n, root, StringComparison.Ordinal) || n.StartsWith(root + separator, StringComparison.Ordinal))];
    }

    public async Task DeleteFolderAsync(string path, CancellationToken cancellationToken)
    {
        var folder = await FolderForAsync(path, cancellationToken).ConfigureAwait(false);
        if (folder.IsOpen)
        {
            await folder.CloseAsync(expunge: false, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await folder.DeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ImapCommandException exception)
        {
            // The client may still remember a folder that is already gone; the server then refuses the command.
            throw new MailFolderNotFoundException("The folder does not exist.", exception);
        }
    }

    public async Task SetFolderSubscribedAsync(string path, bool subscribed, CancellationToken cancellationToken)
    {
        var folder = await FolderForAsync(path, cancellationToken).ConfigureAwait(false);
        if (subscribed)
        {
            await folder.SubscribeAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await folder.UnsubscribeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> MarkFolderReadAsync(string path, CancellationToken cancellationToken)
    {
        var (folder, _) = await OpenAsync(path, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        var unread = await folder.SearchAsync(SearchQuery.NotSeen, cancellationToken).ConfigureAwait(false);
        if (unread.Count == 0)
        {
            return 0;
        }

        await folder.AddFlagsAsync(unread, MessageFlags.Seen, silent: true, cancellationToken).ConfigureAwait(false);
        return unread.Count;
    }

    /// <summary>The folder at <paramref name="path"/>, or the root of the personal namespace for null; a missing one is "not found".</summary>
    private async Task<IMailFolder> FolderForAsync(string? path, CancellationToken cancellationToken)
    {
        try
        {
            if (path is null)
            {
                return client.GetFolder(client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', string.Empty));
            }

            return IsInboxPath(path) ? client.Inbox : await GetFolderAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
        {
            throw new MailFolderNotFoundException("The folder does not exist.", exception);
        }
    }

    /// <summary>Refuses a name that a folder inside <paramref name="parent"/> has already (names are compared without regard to case, as most servers do).</summary>
    private static async Task EnsureFreeAsync(IMailFolder parent, string name, CancellationToken cancellationToken)
    {
        var inside = await parent.GetSubfoldersAsync(StatusItems.None, subscribedOnly: false, cancellationToken).ConfigureAwait(false);
        if (inside.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MailFolderExistsException("A folder with this name exists.");
        }
    }

    public async Task<IReadOnlyList<string>> GetLabelsAsync(CancellationToken cancellationToken)
    {
        var (inbox, _) = await OpenAsync("INBOX", cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false); // read-only (EXAMINE) lists no permanent flags

        // The server lists every keyword it has ever seen for the folder among its permanent flags, and never forgets one:
        // a label that was renamed or deleted would come back. Only the keywords some message of the inbox carries now count.
        var inUse = new List<string>();
        foreach (var keyword in inbox.PermanentKeywords.Where(k => k.Length > 0 && k[0] is not '$' and not '\\'))
        {
            if ((await inbox.SearchAsync(SearchQuery.HasKeyword(keyword), cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                inUse.Add(keyword);
            }
        }

        return LabelsOf(inUse);
    }

    public async Task<IReadOnlyList<string>> UpdateMessageLabelsAsync(MessageId id, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(remove);
        var (folder, uidValidity) = await OpenAsync(id.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var uid = new UniqueId(id.Uid);
        _ = await FlagsOfAsync(folder, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        if (add.Count > 0)
        {
            await folder.AddFlagsAsync(uid, MessageFlags.None, add.Select(LabelName.ToKeyword).ToHashSet(StringComparer.OrdinalIgnoreCase), silent: true, cancellationToken).ConfigureAwait(false);
        }

        if (remove.Count > 0)
        {
            await folder.RemoveFlagsAsync(uid, MessageFlags.None, remove.Select(LabelName.ToKeyword).ToHashSet(StringComparer.OrdinalIgnoreCase), silent: true, cancellationToken).ConfigureAwait(false);
        }

        var found = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken).ConfigureAwait(false);
        var summary = found.FirstOrDefault(m => m.UniqueId == uid) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        return LabelsOf(summary.Keywords);
    }

    /// <summary>The standard keyword (RFC 3503) that says a read receipt was dealt with.</summary>
    private const string ReceiptSentKeyword = "$MDNSent";

    public async Task MarkReceiptSentAsync(MessageId id, CancellationToken cancellationToken)
    {
        var (folder, uidValidity) = await OpenAsync(id.Folder, cancellationToken, FolderAccess.ReadWrite).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var uid = new UniqueId(id.Uid);
        _ = await FlagsOfAsync(folder, uid, cancellationToken).ConfigureAwait(false) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        await folder.AddFlagsAsync(uid, MessageFlags.None, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ReceiptSentKeyword }, silent: true, cancellationToken).ConfigureAwait(false);
    }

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
            var resume = state.Known && quickResync && state.HighestModSeq is > 0;
            try
            {
                if (quickResync)
                {
                    await client.EnableAsync(ImapFeatures.QuickResync, cancellationToken).ConfigureAwait(false);
                }

                _ = resume
                    ? await inbox.OpenAsync(FolderAccess.ReadOnly, state.UidValidity, state.HighestModSeq!.Value, [], cancellationToken).ConfigureAwait(false)
                    : await inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FolderNotFoundException or ImapCommandException or InvalidOperationException)
            {
                throw new MailFolderNotFoundException("The folder does not exist or cannot hold messages.", exception);
            }

            var uidValidity = (uint)inbox.UidValidity;
            var lastUid = (await inbox.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false)).Select(u => u.Id).DefaultIfEmpty(0u).Max();
            var counters = (Total: inbox.Count, Unread: await UnreadAsync(inbox, cancellationToken).ConfigureAwait(false));
            void Remember()
            {
                state.Known = true;
                state.UidValidity = uidValidity;
                state.HighestModSeq = condStore && inbox.HighestModSeq > 0 ? inbox.HighestModSeq : null;
                state.LastUid = lastUid;
                state.Total = counters.Total;
                state.Unread = counters.Unread;
            }

            if (state.Known && state.UidValidity == uidValidity)
            {
                // What happened while no connection was watching, from what the last one knew.
                (lastUid, counters) = await CatchUpAsync(inbox, uidValidity, state, notices.Take(), quickResync, condStore, lastUid, counters, onEvent, cancellationToken).ConfigureAwait(false);
            }
            else if (state.Known)
            {
                await onEvent(new FolderStale(Path)).ConfigureAwait(false); // another folder under the same name: nothing carries over
            }

            Remember();
            _ = notices.Take(); // what was reported while the folder was being looked at is in the state just read
            var idle = client.Capabilities.Contains(ImapCapability.Idle);

            while (!cancellationToken.IsCancellationRequested)
            {
                using var done = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                done.CancelAfter(restartAfter);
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

                var batch = notices.Take();
                if (cancellationToken.IsCancellationRequested || batch.IsEmpty)
                {
                    continue;
                }

                (lastUid, counters) = await AnswerAsync(inbox, uidValidity, batch, lastUid, counters, onEvent, cancellationToken).ConfigureAwait(false);
                Remember(); // after each answer, so that a lost connection costs only what came after it
                _ = notices.Take(); // what our own questions made the server say is already in the answer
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

    public async Task<int> RenameLabelAsync(string oldName, string? newName, CancellationToken cancellationToken)
    {
        var oldKeyword = LabelName.ToKeyword(oldName);
        var newKeyword = newName is null ? null : LabelName.ToKeyword(newName);
        if (newKeyword is not null && string.Equals(oldKeyword, newKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return 0; // keywords do not tell capitals apart: there is nothing to change on the server
        }

        var changed = 0;
        foreach (var candidate in await SelectableFoldersAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                _ = await candidate.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
                var found = await candidate.SearchAsync(SearchQuery.HasKeyword(oldKeyword), cancellationToken).ConfigureAwait(false);
                if (found.Count == 0)
                {
                    continue;
                }

                if (newKeyword is not null)
                {
                    await candidate.AddFlagsAsync(found, MessageFlags.None, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { newKeyword }, silent: true, cancellationToken).ConfigureAwait(false);
                }

                await candidate.RemoveFlagsAsync(found, MessageFlags.None, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { oldKeyword }, silent: true, cancellationToken).ConfigureAwait(false);
                changed += found.Count;
            }
            catch (Exception exception) when (exception is ImapCommandException or FolderNotFoundException or InvalidOperationException)
            {
                // A folder that cannot be opened or searched has nothing of ours to rename.
            }
        }

        return changed;
    }

    /// <summary>Every folder of the mailbox that can hold messages, the inbox included, each once.</summary>
    private async Task<List<IMailFolder>> SelectableFoldersAsync(CancellationToken cancellationToken)
    {
        var root = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', string.Empty);
        var listed = await client.GetFoldersAsync(root, StatusItems.None, subscribedOnly: false, cancellationToken).ConfigureAwait(false);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. new List<IMailFolder>(listed) { client.Inbox }
            .Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent) && seen.Add(f.FullName))];
    }

    public async Task<LabeledMessages> ListLabeledMessagesAsync(string label, int limit, bool includePreview, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var keyword = LabelName.ToKeyword(label);
        var wanted = includePreview ? SummaryItems | MessageSummaryItems.PreviewText : SummaryItems;
        var items = new List<MessageListItem>();
        var total = 0;
        foreach (var candidate in await SelectableFoldersAsync(cancellationToken).ConfigureAwait(false))
        {
            var inbox = IsInbox(candidate);
            if (!inbox && RoleOf(candidate, inbox: false) is FolderRole.Trash or FolderRole.Junk)
            {
                continue; // what was thrown away is not part of "all my mail with this label"
            }

            try
            {
                var path = inbox ? "INBOX" : candidate.FullName;
                var (folder, uidValidity) = await OpenAsync(path, cancellationToken).ConfigureAwait(false);
                var found = (await folder.SearchAsync(SearchQuery.HasKeyword(keyword), cancellationToken).ConfigureAwait(false)).OrderByDescending(u => u.Id).ToList();
                total += found.Count;
                if (found.Count == 0)
                {
                    continue;
                }

                if (!PreviewExtension)
                {
                    client.Capabilities.Disable(ImapCapability.Preview);
                }

                // Only the newest `limit` of a folder can be among the newest `limit` of all of them.
                var fetched = await folder.FetchAsync([.. found.Take(limit)], wanted, cancellationToken).ConfigureAwait(false);
                items.AddRange(fetched.Select(m => ToSummary(path, uidValidity, m)));
            }
            catch (Exception exception) when (exception is MailFolderNotFoundException or ImapCommandException or FolderNotFoundException or InvalidOperationException)
            {
                // A folder that cannot be opened or searched has nothing to show.
            }
        }

        return new LabeledMessages([.. items.OrderByDescending(i => i.Date).ThenByDescending(i => i.Id.Uid).Take(limit)], total);
    }

    private static async Task<MessageFlags?> FlagsOfAsync(IMailFolder folder, UniqueId uid, CancellationToken cancellationToken)
    {
        var found = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, cancellationToken).ConfigureAwait(false);
        return found.FirstOrDefault(m => m.UniqueId == uid) is { } summary ? summary.Flags ?? MessageFlags.None : null;
    }

    private static async Task StoreAsync(IMailFolder folder, UniqueId uid, MessageFlags flag, bool? wanted, CancellationToken cancellationToken)
    {
        if (wanted is true)
        {
            await folder.AddFlagsAsync(uid, flag, silent: true, cancellationToken).ConfigureAwait(false);
        }
        else if (wanted is false)
        {
            await folder.RemoveFlagsAsync(uid, flag, silent: true, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<MessageSource> GetMessageAsync(MessageId id, CancellationToken cancellationToken)
    {
        var (folder, uidValidity) = await OpenAsync(id.Folder, cancellationToken).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var uid = new UniqueId(id.Uid);
        var summaries = await folder.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.Flags, cancellationToken).ConfigureAwait(false);
        var summary = summaries.FirstOrDefault(m => m.UniqueId.Id == id.Uid) ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        if (summary.Size is { } size && size > maxViewableBytes)
        {
            throw new MailMessageTooLargeException(size);
        }

        byte[] content;
        try
        {
            // BODY.PEEK[]: the mail without the side effect of marking it as read.
            using var stream = await folder.GetStreamAsync(uid, cancellationToken: cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream(checked((int)Math.Min(summary.Size ?? 64 * 1024, maxViewableBytes)));
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxViewableBytes)
                {
                    throw new MailMessageTooLargeException(summary.Size ?? 0);
                }

                buffer.Write(chunk, 0, read);
            }

            content = buffer.ToArray();
        }
        catch (MessageNotFoundException exception)
        {
            throw new MailMessageNotFoundException("The message is not in the folder.", exception);
        }

        var flags = summary.Flags ?? MessageFlags.None;
        return new MessageSource(
            id,
            content,
            flags.HasFlag(MessageFlags.Seen),
            flags.HasFlag(MessageFlags.Flagged),
            flags.HasFlag(MessageFlags.Answered),
            flags.HasFlag(MessageFlags.Draft),
            Labels(summary),
            summary.Keywords.Contains(ReceiptSentKeyword, StringComparer.OrdinalIgnoreCase));
    }

    private static string[] Labels(IMessageSummary message) => LabelsOf(message.Keywords);

    /// <summary>The labels among keywords: the system ones ($..., \\...) are not labels; a keyword of ours is shown by the name it stands for.</summary>
    private static string[] LabelsOf(IEnumerable<string>? keywords) =>
        [.. (keywords ?? []).Where(k => k.Length > 0 && k[0] is not '$' and not '\\').Select(LabelName.FromKeyword).Order(StringComparer.Ordinal)];

    private const MessageSummaryItems SummaryItems =
        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate
        | MessageSummaryItems.BodyStructure | MessageSummaryItems.Size | MessageSummaryItems.References;

    private async Task<int> CountUpToAsync(IMailFolder folder, uint uid, bool newestFirst, CancellationToken cancellationToken)
    {
        // Newest first: the cursor message and everything older are left of the page, so count the older ones; the cursor
        // message itself may be gone, which is why it is excluded by UID and not by position.
        if (newestFirst && uid == 1)
        {
            return 0;
        }

        var range = new UniqueIdRange(new UniqueId(1), new UniqueId(newestFirst ? uid - 1 : uid));
        var query = SearchQuery.Uids(range);
        if (client.Capabilities.Contains(ImapCapability.ESearch))
        {
            var result = await folder.SearchAsync(SearchOptions.Count, query, cancellationToken).ConfigureAwait(false);
            return result.Count;
        }

        return (await folder.SearchAsync(query, cancellationToken).ConfigureAwait(false)).Count;
    }

    private static bool IsInboxPath(string path) => string.Equals(path, "INBOX", StringComparison.OrdinalIgnoreCase);

    private static MessageListItem ToSummary(string folder, uint uidValidity, IMessageSummary message)
    {
        var flags = message.Flags ?? MessageFlags.None;
        var envelope = message.Envelope;
        return new MessageListItem(
            new MessageId(folder, uidValidity, message.UniqueId.Id),
            envelope?.From.Mailboxes.Select(ToAddress).FirstOrDefault(),
            [.. (envelope?.To.Mailboxes ?? []).Take(5).Select(ToAddress)],
            envelope?.Subject ?? string.Empty,
            envelope?.Date ?? message.InternalDate ?? DateTimeOffset.UnixEpoch,
            flags.HasFlag(MessageFlags.Seen),
            flags.HasFlag(MessageFlags.Flagged),
            flags.HasFlag(MessageFlags.Answered),
            flags.HasFlag(MessageFlags.Draft),
            message.Attachments.Any(),
            Labels(message),
            message.Size ?? 0,
            PreviewText.Normalize(message.PreviewText),
            ThreadKeyOf(message.References?.FirstOrDefault(), envelope?.InReplyTo, envelope?.MessageId));
    }

    /// <summary>The conversation of a message: the root of its <c>References</c>, else what it answers, else itself.</summary>
    internal static string ThreadKeyOf(string? firstReference, string? inReplyTo, string? messageId)
    {
        var key = new[] { firstReference, inReplyTo, messageId }.Select(k => k?.Trim().Trim('<', '>').Trim()).FirstOrDefault(k => !string.IsNullOrEmpty(k)) ?? string.Empty;
        return key.Length > 200 ? key[..200] : key;
    }

    /// <summary>The search that finds the messages of a conversation: those that name its root in <c>References</c> or <c>In-Reply-To</c>, or are the root.</summary>
    internal static SearchQuery ConversationQuery(IEnumerable<string> keys) =>
        keys.Where(k => k.Length > 0)
            .Select(k => SearchQuery.HeaderContains("References", k).Or(SearchQuery.HeaderContains("In-Reply-To", k)).Or(SearchQuery.HeaderContains("Message-ID", k)))
            .Aggregate((a, b) => a.Or(b));

    public async Task<MessageSearchResult> GetConversationAsync(MessageId id, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (own, uidValidity) = await OpenAsync(id.Folder, cancellationToken).ConfigureAwait(false);
        if (id.UidValidity != uidValidity)
        {
            throw new UidValidityChangedException(id.Folder, id.UidValidity, uidValidity);
        }

        var summaries = await own.FetchAsync([new UniqueId(id.Uid)], SummaryItems, cancellationToken).ConfigureAwait(false);
        var self = summaries.FirstOrDefault() ?? throw new MailMessageNotFoundException("The message is not in the folder.");
        var selfItem = ToSummary(id.Folder, uidValidity, self);
        var keys = new[] { selfItem.ThreadKey, self.Envelope?.MessageId?.Trim('<', '>') ?? string.Empty }.Where(k => k.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0)
        {
            return new MessageSearchResult([selfItem], 1, false); // nothing to link it by: a conversation of one
        }

        var search = ConversationQuery(keys);
        var known = (await ListFoldersAsync(includeShared: false, cancellationToken).ConfigureAwait(false)).Where(f => f.CanContainMessages && f.Role is not (FolderRole.Trash or FolderRole.Junk)).ToList();
        var truncated = known.Count > MessageSearchRequest.MaxFolders;
        var found = new Dictionary<MessageId, MessageListItem> { [selfItem.Id] = selfItem };
        var searched = 0;
        foreach (var info in known.Take(MessageSearchRequest.MaxFolders))
        {
            if (clock.Elapsed > MessageSearchRequest.Budget)
            {
                truncated = true;
                break;
            }

            try
            {
                var (folder, validity) = await OpenAsync(info.Path, cancellationToken).ConfigureAwait(false);
                var uids = (await folder.SearchAsync(search, cancellationToken).ConfigureAwait(false)).Select(u => u.Id).OrderDescending().ToList();
                searched++;
                if (uids.Count > MessageSearchRequest.PerFolderCandidates)
                {
                    truncated = true;
                    uids = uids.GetRange(0, MessageSearchRequest.PerFolderCandidates);
                }

                if (uids.Count == 0)
                {
                    continue;
                }

                var fetched = await folder.FetchAsync([.. uids.Select(u => new UniqueId(u))], SummaryItems, cancellationToken).ConfigureAwait(false);
                foreach (var item in fetched.Select(m => ToSummary(info.Path, validity, m)).Where(i => i.ThreadKey == selfItem.ThreadKey || i.Id == selfItem.Id))
                {
                    found[item.Id] = item;
                }
            }
            catch (FolderNotFoundException)
            {
                truncated = true;
            }
        }

        var ordered = found.Values.OrderBy(i => i.Date).ThenBy(i => i.Id.Folder, StringComparer.Ordinal).ThenBy(i => i.Id.Uid).ToList();
        return new MessageSearchResult(ordered.Take(MessageSearchRequest.MaxLimit).ToList(), searched, truncated || ordered.Count > MessageSearchRequest.MaxLimit);
    }

    private static MailAddressInfo ToAddress(MimeKit.MailboxAddress mailbox) => new(mailbox.Name ?? string.Empty, mailbox.Address);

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

    public async Task<MailQuota?> GetQuotaAsync(CancellationToken cancellationToken)
    {
        if (!client.Capabilities.Contains(ImapCapability.Quota))
        {
            return null;
        }

        try
        {
            var quota = await client.Inbox.GetQuotaAsync(cancellationToken).ConfigureAwait(false);

            // IMAP reports storage in units of 1024 bytes.
            return quota.StorageLimit is { } limit && quota.CurrentStorageSize is { } used
                ? new MailQuota(used * 1024L, limit * 1024L)
                : null;
        }
        catch (ImapCommandException)
        {
            return null; // the server refused: no quota root for this mailbox
        }
    }

    private static bool IsInbox(IMailFolder folder) =>
        folder.Attributes.HasFlag(FolderAttributes.Inbox) || string.Equals(folder.FullName, "INBOX", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A folder by its full name. A folder of another namespace (VIN-228) is not found by a connection that has not listed that namespace yet (a connection
    /// from the pool serves one request after another), so the namespace is listed once and the lookup repeated.
    /// </summary>
    private async Task<IMailFolder> GetFolderAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetFolderAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (FolderNotFoundException)
        {
            var ns = client.OtherNamespaces.Concat(client.SharedNamespaces).FirstOrDefault(n => n.Path.Length > 0 && path.StartsWith(n.Path, StringComparison.Ordinal));
            if (ns is null)
            {
                throw;
            }

            _ = await client.GetFoldersAsync(ns, StatusItems.None, subscribedOnly: false, cancellationToken).ConfigureAwait(false);
            return await client.GetFolderAsync(path, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsInForeignNamespace(IMailFolder folder, List<string> foreign) =>
        foreign.Exists(p => folder.FullName.Equals(p, StringComparison.Ordinal) || (folder.FullName.StartsWith(p, StringComparison.Ordinal) && folder.FullName.Length > p.Length && folder.FullName[p.Length] == folder.DirectorySeparator));

    private static MailFolderInfo Map(IMailFolder folder, HashSet<string> subscribed)
    {
        var inbox = IsInbox(folder);
        var canContain = !folder.Attributes.HasFlag(FolderAttributes.NoSelect);
        var path = inbox ? "INBOX" : folder.FullName;
        var separator = folder.DirectorySeparator;
        var cut = separator == ' ' ? -1 : path.LastIndexOf(separator);
        return new MailFolderInfo(
            path,
            inbox ? "INBOX" : cut < 0 ? path : path[(cut + 1)..],
            cut < 0 ? null : path[..cut],
            RoleOf(folder, inbox),
            canContain,
            canContain ? folder.Count : 0,
            canContain ? folder.Unread : 0,
            inbox || subscribed.Contains(folder.FullName) || folder.Attributes.HasFlag(FolderAttributes.Subscribed));
    }

    private static FolderRole RoleOf(IMailFolder folder, bool inbox)
    {
        if (inbox)
        {
            return FolderRole.Inbox;
        }

        var attributes = folder.Attributes;
        return attributes.HasFlag(FolderAttributes.Drafts) ? FolderRole.Drafts
            : attributes.HasFlag(FolderAttributes.Sent) ? FolderRole.Sent
            : attributes.HasFlag(FolderAttributes.Archive) ? FolderRole.Archive
            : attributes.HasFlag(FolderAttributes.Junk) ? FolderRole.Junk
            : attributes.HasFlag(FolderAttributes.Trash) ? FolderRole.Trash
            : FolderRole.Other;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync(quit: true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or MailKit.ProtocolException or MailKit.ServiceNotConnectedException)
        {
            // The connection is being thrown away anyway.
        }
        finally
        {
            client.Dispose();
        }
    }
}
