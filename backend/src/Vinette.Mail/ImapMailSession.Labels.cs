using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Labels (keywords): list, change, rename, find messages by label.</summary>
internal sealed partial class ImapMailSession
{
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
}
