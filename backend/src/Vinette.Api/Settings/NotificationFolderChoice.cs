using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Settings;

/// <summary>The folders the user chose for notifications, as the watch of the mailbox asks for them (VIN-337).</summary>
public sealed partial class NotificationFolderChoice(IUserSettingsStore settings, ILogger<NotificationFolderChoice> logger) : IWatchedFolders
{
    public async ValueTask<IReadOnlyList<string>> OtherThanInboxAsync(string mailbox, CancellationToken cancellationToken)
    {
        try
        {
            var chosen = await settings.GetAsync(mailbox, cancellationToken).ConfigureAwait(false);
            return [.. chosen.AnnouncedFolders().Where(f => !string.Equals(f, "INBOX", StringComparison.OrdinalIgnoreCase))];
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The watch of the inbox must not be lost over this.
            LogUnreadable(logger, exception.GetType().Name);
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The folders chosen for notifications cannot be read ({Reason}): only the inbox is watched")]
    private static partial void LogUnreadable(ILogger logger, string reason);
}
