namespace Vinette.Core.Settings;

/// <summary>How tight the message list is: with the text preview or without it (DESIGN.md §5).</summary>
public enum ListDensity
{
    /// <summary>The default: a row has the preview.</summary>
    Comfortable,

    /// <summary>A row without the preview.</summary>
    Compact,
}

/// <summary>A signature the user wrote: a name to choose it by and the text that goes under a message. Plain text, several lines.</summary>
/// <param name="Id">Opaque id (assigned by the server), by which a message and the default refer to it.</param>
/// <param name="Name">The name in the list of signatures ("Work").</param>
/// <param name="Text">The text of the signature; line breaks are kept.</param>
public sealed record Signature(string Id, string Name, string Text);

/// <summary>A ready answer the user wrote (VIN-220): a name to choose it by and the text that is put into a message. Plain text, several lines.</summary>
/// <param name="Id">Opaque id (assigned by the server).</param>
/// <param name="Name">The name in the list of templates ("Thanks").</param>
/// <param name="Text">The text; line breaks are kept.</param>
public sealed record ReplyTemplate(string Id, string Name, string Text);

/// <summary>An address the user may send from besides the mailbox itself (an alias), with the name shown beside it.</summary>
/// <param name="Address">The address (as written; compared without regard to case).</param>
/// <param name="Name">The name shown with the address ("Anna Smith"); may be empty.</param>
public sealed record Identity(string Address, string Name);

/// <summary>A search kept under a name (VIN-217): it shows in the sidebar like a folder and is looked for again each time it is opened.</summary>
/// <param name="Id">Opaque id (assigned by the server).</param>
/// <param name="Name">The name in the sidebar.</param>
/// <param name="Query">The parameters of <c>GET /api/v1/search</c> as a query string (<c>q=invoice&amp;attachment=true</c>), without the leading question mark.</param>
public sealed record SavedSearch(string Id, string Name, string Query);

/// <summary>
/// What a user chose in the interface and what does not belong in the mailbox itself: list density, language, colors of
/// labels. One document per mailbox. New settings are added as new properties with a default, so documents written by an
/// older version stay readable and an older version ignores what it does not know.
/// </summary>
public sealed record UserSettings
{
    /// <summary>The most labels with a color a user can have.</summary>
    public const int MaxLabelColors = 200;

    /// <summary>The most labels a user can create.</summary>
    public const int MaxLabels = 200;

    /// <summary>The most senders whose pictures are shown without asking.</summary>
    public const int MaxTrustedImageSenders = 500;

    /// <summary>The colors of the design's palette a label can have (DESIGN.md, "Метки").</summary>
    public static IReadOnlyList<string> LabelPalette { get; } = ["work", "bills", "personal"];

    /// <summary>The most signatures a user can have.</summary>
    public const int MaxSignatures = 20;

    /// <summary>The longest name of a signature, in UTF-16 units.</summary>
    public const int MaxSignatureNameLength = 60;

    /// <summary>The longest text of a signature, in UTF-16 units.</summary>
    public const int MaxSignatureTextLength = 2000;

    /// <summary>The most ready answers a user can keep.</summary>
    public const int MaxReplyTemplates = 30;

    /// <summary>The longest name of a ready answer, in UTF-16 units.</summary>
    public const int MaxReplyTemplateNameLength = 60;

    /// <summary>The longest text of a ready answer, in UTF-16 units.</summary>
    public const int MaxReplyTemplateTextLength = 5000;

    /// <summary>The seconds a sent message can wait for «Undo» (0 sends at once).</summary>
    public static IReadOnlyList<int> UndoSendChoices { get; } = [0, 5, 10, 20, 30];

    /// <summary>The most times a mailbox could have kept in the settings document (VNT-22); they are in their own document now (VNT-23), see <see cref="Mail.ISnoozeStore"/>.</summary>
    public const int MaxSnoozes = Mail.SnoozeNames.MaxEntries;

    /// <summary>The most addresses «From» a user can add.</summary>
    public const int MaxIdentities = 10;

    /// <summary>The most searches a user can keep.</summary>
    public const int MaxSavedSearches = 30;

    /// <summary>The longest name of a saved search.</summary>
    public const int MaxSavedSearchNameLength = 60;

    /// <summary>The longest name shown with an address «From», in UTF-16 units.</summary>
    public const int MaxIdentityNameLength = 100;

    /// <summary>The longest label name or color, in UTF-16 units.</summary>
    public const int MaxTextLength = 64;

    /// <summary>The most folders new mail can be announced for (VIN-337): each one beyond the inbox is a question to the mail server at every check.</summary>
    public const int MaxNotificationFolders = 10;

    /// <summary>What a user without any saved settings gets.</summary>
    public static UserSettings Default { get; } = new();

    /// <summary>The list density.</summary>
    public ListDensity Density { get; init; } = ListDensity.Comfortable;

    /// <summary>Whether the list shows one row per conversation (VIN-215) instead of one per message.</summary>
    public bool GroupConversations { get; init; }

    /// <summary>The interface language ("ru", "en"); null follows the browser.</summary>
    public string? Language { get; init; }

    /// <summary>The color of each label by the label's name; the color is a key from the palette of the design, not CSS.</summary>
    public IReadOnlyDictionary<string, string> LabelColors { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The labels the user created, by name, so that a label lives before any message has it (the server only knows a label
    /// through the messages that carry it). Sorted, without repeats (names are compared without regard to case).
    /// </summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>The signatures the user wrote, in the order they are listed.</summary>
    public IReadOnlyList<Signature> Signatures { get; init; } = [];

    /// <summary>The id of the signature put under new messages unless another is chosen; null if none is.</summary>
    public string? DefaultSignatureId { get; init; }

    /// <summary>How long a message waits after «Send» so that it can still be taken back (VIN-220); 0 sends at once.</summary>
    public int UndoSendSeconds { get; init; } = 10;

    /// <summary>The ready answers the user wrote, in the order they are listed.</summary>
    public IReadOnlyList<ReplyTemplate> ReplyTemplates { get; init; } = [];

    /// <summary>The addresses the user may send from besides the mailbox itself, in the order they are listed.</summary>
    public IReadOnlyList<Identity> Identities { get; init; } = [];

    /// <summary>
    /// Times that version VNT-22 kept here. They are moved to the document of <see cref="Mail.ISnoozeStore"/> at the first use (VNT-23) and this list is empty
    /// from then on; it stays only to read what was written before. Not shown in the interface.
    /// </summary>
    public IReadOnlyList<Mail.SnoozeEntry> Snoozes { get; init; } = [];

    /// <summary>The searches the user kept, in the order of the sidebar.</summary>
    public IReadOnlyList<SavedSearch> SavedSearches { get; init; } = [];

    /// <summary>
    /// The folders whose new mail is announced, by their paths (VIN-337); null until the user chooses, which means the inbox only. An empty list
    /// announces nothing.
    /// </summary>
    public IReadOnlyList<string>? NotificationFolders { get; init; }

    /// <summary>The folders whose new mail is announced now.</summary>
    public IReadOnlyList<string> AnnouncedFolders() => NotificationFolders ?? DefaultNotificationFolders;

    private static readonly string[] DefaultNotificationFolders = ["INBOX"];

    /// <summary>Whether new mail in this folder is announced. The inbox is named without regard to case, other folders exactly.</summary>
    public bool Announces(string folder) =>
        AnnouncedFolders().Any(f => IsInbox(f) ? IsInbox(folder) : string.Equals(f, folder, StringComparison.Ordinal));

    private static bool IsInbox(string folder) => string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase);

    /// <summary>The chosen color of a label (a key of <see cref="LabelPalette"/>), or null if it has none; the name is compared without regard to case.</summary>
    public string? ColorOf(string label) =>
        LabelColors.FirstOrDefault(p => string.Equals(p.Key, label, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>These settings with the label in the list of labels (once) and, if <paramref name="color"/> is given, with its color; null leaves the color as it is, an empty text removes it.</summary>
    public UserSettings WithLabel(string label, string? color = null)
    {
        var labels = Labels.Where(l => !Mail.LabelName.Same(l, label)).Append(label).Order(StringComparer.CurrentCultureIgnoreCase);
        return (this with { Labels = [.. labels] }).WithColor(label, color);
    }

    /// <summary>These settings without the label: not in the list of labels and without a color.</summary>
    public UserSettings WithoutLabel(string label) =>
        (this with { Labels = [.. Labels.Where(l => !Mail.LabelName.Same(l, label))] }).WithColor(label, string.Empty);

    /// <summary>These settings with the label renamed (its color goes with it).</summary>
    public UserSettings WithRenamedLabel(string from, string to)
    {
        var color = ColorOf(from);
        return WithoutLabel(from).WithLabel(to, color);
    }

    private UserSettings WithColor(string label, string? color)
    {
        if (color is null)
        {
            return this;
        }

        var colors = LabelColors.Where(p => !string.Equals(p.Key, label, StringComparison.OrdinalIgnoreCase)).ToDictionary(p => p.Key, p => p.Value);
        if (color.Length > 0)
        {
            colors[label] = color;
        }

        return this with { LabelColors = colors };
    }

    /// <summary>
    /// The addresses (lower case, exactly as written in From) whose pictures from the web are shown without asking, when
    /// the sender check of the message is "verified". Sorted, without repeats.
    /// </summary>
    public IReadOnlyList<string> TrustedImageSenders { get; init; } = [];

    /// <summary>Whether pictures of the sender with this address are shown without asking (the address is compared without regard to case).</summary>
    public bool TrustsImagesFrom(string? address) =>
        !string.IsNullOrWhiteSpace(address) && TrustedImageSenders.Contains(address.Trim().ToLowerInvariant(), StringComparer.Ordinal);

    /// <summary>These settings with the sender added to (<paramref name="trusted"/>) or removed from the senders whose pictures are shown.</summary>
    public UserSettings WithImageSender(string address, bool trusted)
    {
        var key = address.Trim().ToLowerInvariant();
        var senders = TrustedImageSenders.Where(a => a != key);
        return this with { TrustedImageSenders = [.. (trusted ? senders.Append(key) : senders).Order(StringComparer.Ordinal)] };
    }

    /// <summary>
    /// Whether the settings are within the limits the store accepts (sizes and counts, no empty or control-character
    /// names): the store refuses what is not, so a client cannot fill the disk.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1502", Justification = "Complexity 55 when the limit of 25 was introduced (VIN-316).")]
    public bool IsValid(out string? problem)
    {
        problem = null;
        if (!Enum.IsDefined(Density))
        {
            problem = "Density is not a known value.";
        }
        else if (Language is { } language && (language.Length is 0 or > 16 || language.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
        {
            problem = "Language must be a short language tag such as ru or en-GB.";
        }
        else if (TrustedImageSenders.Count > MaxTrustedImageSenders)
        {
            problem = $"At most {MaxTrustedImageSenders} senders can be trusted with pictures.";
        }
        else if (TrustedImageSenders.Any(a => a.Length is 0 or > 254 || a.Any(char.IsControl) || a.Trim().Length == 0))
        {
            problem = "A trusted sender must be an address of 1 to 254 characters without control characters.";
        }
        else if (Labels.Count > MaxLabels)
        {
            problem = $"At most {MaxLabels} labels can be created.";
        }
        else if (Labels.Any(l => !IsText(l)))
        {
            problem = $"Label names must be text of 1 to {MaxTextLength} characters without control characters.";
        }
        else if (LabelColors.Count > MaxLabelColors)
        {
            problem = $"At most {MaxLabelColors} labels can have a color.";
        }
        else if (LabelColors.Any(p => !IsText(p.Key) || !IsText(p.Value)))
        {
            problem = $"Label names and colors must be text of 1 to {MaxTextLength} characters without control characters.";
        }
        else if (Signatures.Count > MaxSignatures)
        {
            problem = $"At most {MaxSignatures} signatures can be kept.";
        }
        else if (Signatures.Any(g => g.Id.Length is 0 or > 64 || g.Name.Trim().Length is 0 || g.Name.Length > MaxSignatureNameLength || g.Name.Any(char.IsControl)))
        {
            problem = $"A signature needs a name of 1 to {MaxSignatureNameLength} characters without control characters.";
        }
        else if (Signatures.Any(g => g.Text.Length > MaxSignatureTextLength || g.Text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
        {
            problem = $"The text of a signature can have at most {MaxSignatureTextLength} characters, without control characters other than line breaks.";
        }
        else if (Signatures.Select(g => g.Id).Distinct(StringComparer.Ordinal).Count() != Signatures.Count)
        {
            problem = "Two signatures have the same id.";
        }
        else if (!UndoSendChoices.Contains(UndoSendSeconds))
        {
            problem = "The time to take a sent message back must be 0, 5, 10, 20 or 30 seconds.";
        }
        else if (ReplyTemplates.Count > MaxReplyTemplates)
        {
            problem = $"At most {MaxReplyTemplates} ready answers can be kept.";
        }
        else if (ReplyTemplates.Any(r => r.Id.Length is 0 or > 64 || r.Name.Trim().Length is 0 || r.Name.Length > MaxReplyTemplateNameLength || r.Name.Any(char.IsControl)))
        {
            problem = $"A ready answer needs a name of 1 to {MaxReplyTemplateNameLength} characters without control characters.";
        }
        else if (ReplyTemplates.Any(r => r.Text.Length > MaxReplyTemplateTextLength || r.Text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
        {
            problem = $"The text of a ready answer can have at most {MaxReplyTemplateTextLength} characters, without control characters other than line breaks.";
        }
        else if (ReplyTemplates.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != ReplyTemplates.Count)
        {
            problem = "Two ready answers have the same id.";
        }
        else if (Identities.Count > MaxIdentities)
        {
            problem = $"At most {MaxIdentities} sender addresses can be added.";
        }
        else if (Identities.Any(i => !IsAddress(i.Address) || i.Name.Length > MaxIdentityNameLength || i.Name.Any(char.IsControl)))
        {
            problem = $"A sender address must be an address (name@domain) without spaces; its name can have at most {MaxIdentityNameLength} characters, without control characters.";
        }
        else if (Identities.Select(i => i.Address).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Identities.Count)
        {
            problem = "The same sender address is listed twice.";
        }
        else if (SavedSearches.Count > MaxSavedSearches)
        {
            problem = $"At most {MaxSavedSearches} searches can be kept.";
        }
        else if (SavedSearches.Any(s => s.Id.Length is 0 or > 64 || s.Name.Trim().Length is 0 || s.Name.Length > MaxSavedSearchNameLength || s.Name.Any(char.IsControl) || s.Query.Length is 0 or > 1000 || s.Query.Any(char.IsControl)))
        {
            problem = $"A saved search needs a name of 1 to {MaxSavedSearchNameLength} characters and a query of 1 to 1000 characters, without control characters.";
        }
        else if (SavedSearches.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != SavedSearches.Count || SavedSearches.Select(s => s.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != SavedSearches.Count)
        {
            problem = "Two saved searches have the same id or name.";
        }
        else if (NotificationFolders is { } announced && (announced.Count > MaxNotificationFolders
            || announced.Any(f => f.Length is 0 or > 255 || f.Any(char.IsControl))
            || announced.Distinct(StringComparer.Ordinal).Count() != announced.Count))
        {
            problem = $"At most {MaxNotificationFolders} different folders can be chosen for notifications.";
        }
        else if (Snoozes.Count > MaxSnoozes)
        {
            problem = $"At most {MaxSnoozes} postponed messages and reminders can be kept.";
        }
        else if (Snoozes.Any(e => !Enum.IsDefined(e.Kind) || !Mail.SnoozeNames.CanKeepUnder(e.MessageId) || e.Folder.Length is 0 or > 255 || e.Folder.Any(char.IsControl)))
        {
            problem = "A postponed message needs a folder and a Message-ID of 1 to 400 characters without control characters.";
        }
        else if (DefaultSignatureId is { } chosen && !Signatures.Any(g => g.Id == chosen))
        {
            problem = "The default signature is not among the signatures.";
        }

        return problem is null;
    }

    /// <summary>A plain address: one @ with something on each side, at most 254 characters, no spaces, control characters, quotes or angle brackets.</summary>
    public static bool IsAddress(string? address) =>
        address is { Length: > 2 and <= 254 }
        && address.Count(c => c == '@') == 1
        && address[0] != '@' && address[^1] != '@'
        && !address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '"' or ',' or ';' or '(' or ')' or '\\');

    private static bool IsText(string text) =>
        text.Length is > 0 and <= MaxTextLength && !text.Any(char.IsControl) && text.Trim().Length > 0;
}

/// <summary>The settings were rejected: they are outside the limits (see <see cref="UserSettings.IsValid"/>).</summary>
public sealed class InvalidSettingsException(string message) : Exception(message);

/// <summary>Keeps the settings of the users: one <see cref="UserSettings"/> document per mailbox.</summary>
public interface IUserSettingsStore
{
    /// <summary>The settings of <paramref name="mailbox"/>; the defaults if nothing was saved (or what was saved cannot be read).</summary>
    Task<UserSettings> GetAsync(string mailbox, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the settings atomically: reads the current ones, applies <paramref name="change"/>, saves the result and
    /// returns it. Two changes at once never lose each other.
    /// </summary>
    /// <exception cref="InvalidSettingsException">The result is outside the limits; nothing is saved.</exception>
    Task<UserSettings> UpdateAsync(string mailbox, Func<UserSettings, UserSettings> change, CancellationToken cancellationToken);

    /// <summary>Removes everything kept for <paramref name="mailbox"/>.</summary>
    Task DeleteAsync(string mailbox, CancellationToken cancellationToken);
}
