namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "SharedMailboxes" section (VIN-228, ADR-0027): the folders other people have shared with the user on the mail server (IMAP NAMESPACE,
/// RFC 2342; the rights come from IMAP ACL, RFC 4314) are listed in the sidebar next to the user's own. Vinette grants nothing: what a user may see
/// and do in such a folder is what the mail server's ACL says, and the server refuses the rest on every command.
/// </summary>
public sealed class SharedMailboxesOptions
{
    public const string SectionName = "SharedMailboxes";

    /// <summary>Whether the "other users" and "shared" namespaces are listed. Off by default (an extra round trip per folder for the rights).</summary>
    public bool Enabled { get; set; }
}
