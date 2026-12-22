namespace Vinette.Core.Mail;

/// <summary>Which folders of a mailbox, beside the inbox, the watch of the mailbox checks for new mail (VIN-337, ADR-0040).</summary>
public interface IWatchedFolders
{
    /// <summary>The paths of the folders; empty when only the inbox is of interest. It never throws for a choice that cannot be read.</summary>
    ValueTask<IReadOnlyList<string>> OtherThanInboxAsync(string mailbox, CancellationToken cancellationToken);
}
