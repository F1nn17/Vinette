using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Core.Tests;

/// <summary>
/// Every rule of <see cref="UserSettings.IsValid"/> with its message and the order the rules are looked at in (VIN-336): each case breaks one rule, and the
/// order test breaks several at once.
/// </summary>
public sealed class UserSettingsRulesTests
{
    private const string LongId = "0123456789012345678901234567890123456789012345678901234567890123x";

    private static string Text(int length) => new('a', length);

    private static Signature Sign(string id = "s", string name = "Work", string text = "Regards") => new(id, name, text);

    private static ReplyTemplate Template(string id = "r", string name = "Thanks", string text = "Thank you") => new(id, name, text);

    private static SavedSearch Search(string id = "f", string name = "Invoices", string query = "q=invoice") => new(id, name, query);

    private static SnoozeEntry Snooze(SnoozeKind kind = default, string folder = "INBOX", string messageId = "<a@example.org>") =>
        new(kind, folder, messageId, DateTimeOffset.UnixEpoch);

    private static List<T> Many<T>(int count, Func<int, T> make) => [.. Enumerable.Range(0, count).Select(make)];

    private static readonly Dictionary<string, (UserSettings Settings, string Problem)> Refused = new()
    {
        ["density"] = (new() { Density = (ListDensity)7 }, "Density is not a known value."),
        ["language empty"] = (new() { Language = "" }, "Language must be a short language tag such as ru or en-GB."),
        ["language long"] = (new() { Language = Text(17) }, "Language must be a short language tag such as ru or en-GB."),
        ["language characters"] = (new() { Language = "en_GB" }, "Language must be a short language tag such as ru or en-GB."),
        ["senders count"] = (new() { TrustedImageSenders = Many(501, i => $"a{i}@example.org") }, "At most 500 senders can be trusted with pictures."),
        ["sender empty"] = (new() { TrustedImageSenders = [""] }, "A trusted sender must be an address of 1 to 254 characters without control characters."),
        ["sender long"] = (new() { TrustedImageSenders = [Text(255)] }, "A trusted sender must be an address of 1 to 254 characters without control characters."),
        ["sender control"] = (new() { TrustedImageSenders = ["a\n@b"] }, "A trusted sender must be an address of 1 to 254 characters without control characters."),
        ["sender blank"] = (new() { TrustedImageSenders = ["  "] }, "A trusted sender must be an address of 1 to 254 characters without control characters."),
        ["labels count"] = (new() { Labels = Many(201, i => $"l{i}") }, "At most 200 labels can be created."),
        ["label long"] = (new() { Labels = [Text(65)] }, "Label names must be text of 1 to 64 characters without control characters."),
        ["label blank"] = (new() { Labels = [" "] }, "Label names must be text of 1 to 64 characters without control characters."),
        ["colors count"] = (new() { LabelColors = Many(201, i => i).ToDictionary(i => $"l{i}", _ => "work") }, "At most 200 labels can have a color."),
        ["color name"] = (new() { LabelColors = new Dictionary<string, string> { [""] = "work" } }, "Label names and colors must be text of 1 to 64 characters without control characters."),
        ["color value"] = (new() { LabelColors = new Dictionary<string, string> { ["a"] = "" } }, "Label names and colors must be text of 1 to 64 characters without control characters."),
        ["signatures count"] = (new() { Signatures = Many(21, i => Sign($"s{i}")) }, "At most 20 signatures can be kept."),
        ["signature without id"] = (new() { Signatures = [Sign(id: "")] }, "A signature needs a name of 1 to 60 characters without control characters."),
        ["signature long id"] = (new() { Signatures = [Sign(id: LongId)] }, "A signature needs a name of 1 to 60 characters without control characters."),
        ["signature blank name"] = (new() { Signatures = [Sign(name: " ")] }, "A signature needs a name of 1 to 60 characters without control characters."),
        ["signature long name"] = (new() { Signatures = [Sign(name: Text(61))] }, "A signature needs a name of 1 to 60 characters without control characters."),
        ["signature control name"] = (new() { Signatures = [Sign(name: "a\nb")] }, "A signature needs a name of 1 to 60 characters without control characters."),
        ["signature long text"] = (new() { Signatures = [Sign(text: Text(2001))] }, "The text of a signature can have at most 2000 characters, without control characters other than line breaks."),
        ["signature control text"] = (new() { Signatures = [Sign(text: "a\0b")] }, "The text of a signature can have at most 2000 characters, without control characters other than line breaks."),
        ["signature ids"] = (new() { Signatures = [Sign(), Sign(name: "Home")] }, "Two signatures have the same id."),
        ["undo"] = (new() { UndoSendSeconds = 7 }, "The time to take a sent message back must be 0, 5, 10, 20 or 30 seconds."),
        ["templates count"] = (new() { ReplyTemplates = Many(31, i => Template($"r{i}")) }, "At most 30 ready answers can be kept."),
        ["template without id"] = (new() { ReplyTemplates = [Template(id: "")] }, "A ready answer needs a name of 1 to 60 characters without control characters."),
        ["template long id"] = (new() { ReplyTemplates = [Template(id: LongId)] }, "A ready answer needs a name of 1 to 60 characters without control characters."),
        ["template blank name"] = (new() { ReplyTemplates = [Template(name: " ")] }, "A ready answer needs a name of 1 to 60 characters without control characters."),
        ["template long name"] = (new() { ReplyTemplates = [Template(name: Text(61))] }, "A ready answer needs a name of 1 to 60 characters without control characters."),
        ["template control name"] = (new() { ReplyTemplates = [Template(name: "a\tb")] }, "A ready answer needs a name of 1 to 60 characters without control characters."),
        ["template long text"] = (new() { ReplyTemplates = [Template(text: Text(5001))] }, "The text of a ready answer can have at most 5000 characters, without control characters other than line breaks."),
        ["template control text"] = (new() { ReplyTemplates = [Template(text: "a\0b")] }, "The text of a ready answer can have at most 5000 characters, without control characters other than line breaks."),
        ["template ids"] = (new() { ReplyTemplates = [Template(), Template(name: "No")] }, "Two ready answers have the same id."),
        ["identities count"] = (new() { Identities = Many(11, i => new Identity($"a{i}@example.org", "")) }, "At most 10 sender addresses can be added."),
        ["identity address"] = (new() { Identities = [new Identity("nobody", "")] }, "A sender address must be an address (name@domain) without spaces; its name can have at most 100 characters, without control characters."),
        ["identity long name"] = (new() { Identities = [new Identity("a@example.org", Text(101))] }, "A sender address must be an address (name@domain) without spaces; its name can have at most 100 characters, without control characters."),
        ["identity control name"] = (new() { Identities = [new Identity("a@example.org", "a\nb")] }, "A sender address must be an address (name@domain) without spaces; its name can have at most 100 characters, without control characters."),
        ["identity twice"] = (new() { Identities = [new Identity("a@example.org", ""), new Identity("A@example.org", "")] }, "The same sender address is listed twice."),
        ["searches count"] = (new() { SavedSearches = Many(31, i => Search($"f{i}", $"n{i}")) }, "At most 30 searches can be kept."),
        ["search without id"] = (new() { SavedSearches = [Search(id: "")] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search long id"] = (new() { SavedSearches = [Search(id: LongId)] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search blank name"] = (new() { SavedSearches = [Search(name: " ")] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search long name"] = (new() { SavedSearches = [Search(name: Text(61))] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search control name"] = (new() { SavedSearches = [Search(name: "a\nb")] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search empty query"] = (new() { SavedSearches = [Search(query: "")] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search long query"] = (new() { SavedSearches = [Search(query: Text(1001))] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search control query"] = (new() { SavedSearches = [Search(query: "q=a\n")] }, "A saved search needs a name of 1 to 60 characters and a query of 1 to 1000 characters, without control characters."),
        ["search ids"] = (new() { SavedSearches = [Search(), Search(name: "Other")] }, "Two saved searches have the same id or name."),
        ["search names"] = (new() { SavedSearches = [Search(), Search(id: "g", name: " invoices ")] }, "Two saved searches have the same id or name."),
        ["folders count"] = (new() { NotificationFolders = Many(11, i => $"f{i}") }, "At most 10 different folders can be chosen for notifications."),
        ["folder empty"] = (new() { NotificationFolders = [""] }, "At most 10 different folders can be chosen for notifications."),
        ["folder long"] = (new() { NotificationFolders = [Text(256)] }, "At most 10 different folders can be chosen for notifications."),
        ["folder control"] = (new() { NotificationFolders = ["a\n"] }, "At most 10 different folders can be chosen for notifications."),
        ["folder twice"] = (new() { NotificationFolders = ["a", "a"] }, "At most 10 different folders can be chosen for notifications."),
        ["snoozes count"] = (new() { Snoozes = Many(501, i => Snooze(messageId: $"<{i}@example.org>")) }, "At most 500 postponed messages and reminders can be kept."),
        ["snooze kind"] = (new() { Snoozes = [Snooze(kind: (SnoozeKind)9)] }, "A postponed message needs a folder and a Message-ID of 1 to 400 characters without control characters."),
        ["snooze message id"] = (new() { Snoozes = [Snooze(messageId: "")] }, "A postponed message needs a folder and a Message-ID of 1 to 400 characters without control characters."),
        ["snooze no folder"] = (new() { Snoozes = [Snooze(folder: "")] }, "A postponed message needs a folder and a Message-ID of 1 to 400 characters without control characters."),
        ["snooze long folder"] = (new() { Snoozes = [Snooze(folder: Text(256))] }, "A postponed message needs a folder and a Message-ID of 1 to 400 characters without control characters."),
        ["snooze control folder"] = (new() { Snoozes = [Snooze(folder: "a\n")] }, "A postponed message needs a folder and a Message-ID of 1 to 400 characters without control characters."),
        ["default signature"] = (new() { Signatures = [Sign()], DefaultSignatureId = "other" }, "The default signature is not among the signatures."),
    };

    public static TheoryData<string> RefusedCases => [.. Refused.Keys];

    [Theory]
    [MemberData(nameof(RefusedCases))]
    public void Each_Rule_Refuses_With_Its_Message(string name)
    {
        var (settings, expected) = Refused[name];

        Assert.False(settings.IsValid(out var problem));
        Assert.Equal(expected, problem);
    }

    [Fact]
    public void Settings_At_Every_Limit_Are_Taken()
    {
        var settings = new UserSettings
        {
            Density = ListDensity.Compact,
            Language = "en-GB-oxendict12",
            TrustedImageSenders = [.. Many(499, i => $"a{i}@example.org"), Text(254)],
            Labels = [.. Many(199, i => $"l{i}"), Text(64)],
            LabelColors = Many(200, i => i).ToDictionary(i => $"l{i}", _ => Text(64)),
            Signatures = Many(20, i => Sign($"s{i}", Text(60), Text(1998) + "\r\n")),
            DefaultSignatureId = "s19",
            UndoSendSeconds = 0,
            ReplyTemplates = Many(30, i => Template($"r{i}", Text(60), Text(4999) + "\t")),
            Identities = Many(10, i => new Identity($"a{i}@example.org", Text(100))),
            SavedSearches = Many(30, i => Search($"f{i}", $"{i}".PadRight(60, 'n'), Text(1000))),
            NotificationFolders = [.. Many(9, i => $"f{i}"), Text(255)],
            Snoozes = Many(500, i => Snooze(folder: Text(255), messageId: $"<{i}@example.org>")),
        };

        Assert.True(settings.IsValid(out var problem), problem);
        Assert.Null(problem);
    }

    [Fact]
    public void The_First_Broken_Rule_Is_The_One_Reported()
    {
        string[] order =
        [
            "density", "language long", "senders count", "labels count", "colors count", "signatures count", "undo", "templates count", "identities count",
            "searches count", "folders count", "snoozes count", "default signature",
        ];
        for (var first = 0; first < order.Length; first++)
        {
            var settings = new UserSettings();
            foreach (var name in order[first..])
            {
                settings = With(settings, name);
            }

            Assert.False(settings.IsValid(out var problem));
            Assert.Equal(Refused[order[first]].Problem, problem);
        }
    }

    private static UserSettings With(UserSettings settings, string name)
    {
        var broken = Refused[name].Settings;
        return name switch
        {
            "density" => settings with { Density = broken.Density },
            "language long" => settings with { Language = broken.Language },
            "senders count" => settings with { TrustedImageSenders = broken.TrustedImageSenders },
            "labels count" => settings with { Labels = broken.Labels },
            "colors count" => settings with { LabelColors = broken.LabelColors },
            "signatures count" => settings with { Signatures = broken.Signatures },
            "undo" => settings with { UndoSendSeconds = broken.UndoSendSeconds },
            "templates count" => settings with { ReplyTemplates = broken.ReplyTemplates },
            "identities count" => settings with { Identities = broken.Identities },
            "searches count" => settings with { SavedSearches = broken.SavedSearches },
            "folders count" => settings with { NotificationFolders = broken.NotificationFolders },
            "snoozes count" => settings with { Snoozes = broken.Snoozes },
            _ => settings with { DefaultSignatureId = broken.DefaultSignatureId },
        };
    }
}
