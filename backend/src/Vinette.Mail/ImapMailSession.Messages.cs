using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Reading: lists, searches, a message and its conversation.</summary>
internal sealed partial class ImapMailSession
{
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
}
