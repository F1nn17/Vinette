using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>
/// One authenticated IMAP connection. Not thread-safe by design: the connection manager lets only one command run at a time.
/// </summary>
internal sealed partial class ImapMailSession(ImapClient client, bool previewExtension = true, long maxViewableBytes = MessageLimits.MaxViewableBytes) : IMailSession
{
    static ImapMailSession() => LegacyCharsets.Ensure();

    private bool PreviewExtension => previewExtension;

    public bool IsConnected => client.IsConnected && client.IsAuthenticated;

    public Task PingAsync(CancellationToken cancellationToken) => client.NoOpAsync(cancellationToken);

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

    private static bool IsInboxPath(string path) => string.Equals(path, "INBOX", StringComparison.OrdinalIgnoreCase);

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
