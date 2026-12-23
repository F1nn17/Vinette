namespace Vinette.Core.Mail;

/// <summary>
/// What a watch of the inbox knows about it, kept by the watcher from one watching connection to the next. A connection that is
/// lost and opened again starts from this instead of from nothing, so that what happened meanwhile (mail that arrived, messages
/// that were removed or marked) is found out and reported (VIN-086) instead of being missed. The session fills it in as it goes.
/// </summary>
public sealed class MailboxWatchState
{
    /// <summary>The state was filled in by an earlier connection.</summary>
    public bool Known { get; set; }

    /// <summary>The folder's <c>UIDVALIDITY</c> then; another value now means a different folder, and nothing carries over.</summary>
    public uint UidValidity { get; set; }

    /// <summary>The server's mod-sequence of the folder then (CONDSTORE); null if the server has none.</summary>
    public ulong? HighestModSeq { get; set; }

    /// <summary>The highest UID there was: mail with a higher one arrived since.</summary>
    public uint LastUid { get; set; }

    /// <summary>How many messages the folder had.</summary>
    public int Total { get; set; }

    /// <summary>How many of them were unread.</summary>
    public int Unread { get; set; }

    /// <summary>Asks which folders beside the inbox are checked for new mail; null when none ever is. Set by the watcher.</summary>
    public Func<CancellationToken, ValueTask<IReadOnlyList<string>>>? OtherFolders { get; set; }

    /// <summary>How often the <see cref="OtherFolders"/> are asked about.</summary>
    public TimeSpan OtherFoldersEvery { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>What the last check saw of each of the other folders, by path, so that only what came after it is new.</summary>
    public Dictionary<string, FolderPosition> Others { get; } = new(StringComparer.Ordinal);
}

/// <summary>Where a folder stood at a check.</summary>
/// <param name="UidValidity">The folder's <c>UIDVALIDITY</c>.</param>
/// <param name="UidNext">The UID the next message will get: a message at or above it arrived later.</param>
/// <param name="Total">Messages in the folder.</param>
/// <param name="Unread">Unread messages in it.</param>
public readonly record struct FolderPosition(uint UidValidity, uint UidNext, int Total, int Unread);
