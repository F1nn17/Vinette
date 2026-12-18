namespace Vinette.Core.Mail;

/// <summary>
/// A search across folders (VIN-217): words, a sender, a period, a size, "with attachment", "unread". Every condition that is given must hold. It is bounded so that
/// one request cannot keep the mail server busy: at most <see cref="MaxFolders"/> folders, <see cref="PerFolderCandidates"/> of the newest matches of each, the answer cut
/// at <see cref="Limit"/> and the whole search at <see cref="Budget"/> (what was not reached is reported as <see cref="MessageSearchResult.Truncated"/>).
/// </summary>
/// <param name="Folders">The folders to look in; null looks in all folders that hold messages except the trash and the spam folder.</param>
/// <param name="Terms">Words that must all be found (see <see cref="MessageSearch.Terms"/>); null for none.</param>
/// <param name="Scope">Where the words are looked for.</param>
/// <param name="From">A part of the sender's name or address.</param>
/// <param name="Since">Received on or after this day.</param>
/// <param name="Before">Received before this day.</param>
/// <param name="MinSize">At least this many bytes.</param>
/// <param name="MaxSize">At most this many bytes.</param>
/// <param name="WithAttachment">Only messages with a file attached.</param>
/// <param name="UnreadOnly">Only unread messages.</param>
/// <param name="FlaggedOnly">Only flagged messages.</param>
/// <param name="Limit">The most messages in the answer, the newest first.</param>
public sealed record MessageSearchRequest(
    IReadOnlyList<string>? Folders,
    IReadOnlyList<string>? Terms,
    MessageSearchScope Scope,
    string? From,
    DateOnly? Since,
    DateOnly? Before,
    long? MinSize,
    long? MaxSize,
    bool WithAttachment,
    bool UnreadOnly,
    bool FlaggedOnly,
    int Limit)
{
    /// <summary>The answer when no limit is asked for.</summary>
    public const int DefaultLimit = 100;

    /// <summary>The most messages one search returns.</summary>
    public const int MaxLimit = 200;

    /// <summary>The most folders one search looks in.</summary>
    public const int MaxFolders = 40;

    /// <summary>How many of the newest matches of one folder are looked at.</summary>
    public const int PerFolderCandidates = 300;

    /// <summary>The longest part of a sender that is searched for.</summary>
    public const int MaxFromLength = 100;

    /// <summary>The time the whole search may take.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>Whether there is anything to look for (a search with no condition would list the whole mailbox).</summary>
    public bool HasCondition =>
        Terms is { Count: > 0 } || !string.IsNullOrWhiteSpace(From) || Since is not null || Before is not null
        || MinSize is not null || MaxSize is not null || WithAttachment || UnreadOnly || FlaggedOnly;
}

/// <summary>What a search across folders found.</summary>
/// <param name="Items">The newest matches, newest first.</param>
/// <param name="FoldersSearched">In how many folders the server was asked.</param>
/// <param name="Truncated">There may be more matches than are shown (a limit or the time ran out).</param>
public sealed record MessageSearchResult(IReadOnlyList<MessageListItem> Items, int FoldersSearched, bool Truncated);
