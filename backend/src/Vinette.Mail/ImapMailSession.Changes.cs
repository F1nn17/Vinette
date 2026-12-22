using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Changing messages: flags, moves, deletes, appends.</summary>
internal sealed partial class ImapMailSession
{
    /// <summary>Tests only: false moves messages by COPY, mark and expunge even if the server has MOVE.</summary>
    internal bool MoveExtension { get; init; } = true;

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
}
