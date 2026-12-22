using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Folders: listing, creating, moving, deleting, subscribing, quota.</summary>
internal sealed partial class ImapMailSession
{
    /// <summary>VIN-228: list the folders of the "other users" and "shared" namespaces too (with the rights the user has on them).</summary>
    internal bool IncludeSharedNamespaces { get; init; }

    /// <summary>The most folders taken from the other namespaces: a server with thousands of shared folders must not slow the sidebar down.</summary>
    internal const int MaxSharedFolders = 200;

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

    /// <summary>Refuses a name that a folder inside <paramref name="parent"/> has already (names are compared without regard to case, as most servers do).</summary>
    private static async Task EnsureFreeAsync(IMailFolder parent, string name, CancellationToken cancellationToken)
    {
        var inside = await parent.GetSubfoldersAsync(StatusItems.None, subscribedOnly: false, cancellationToken).ConfigureAwait(false);
        if (inside.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new MailFolderExistsException("A folder with this name exists.");
        }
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
}
