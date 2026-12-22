using System.Text;
using MimeKit;
using Vinette.Core.Calendar;
using Vinette.Core.Contacts;
using Vinette.Core.Filters;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// A line break, a control character or a piece of the format put into every place where a user's text goes (VIN-311, ASVS 5.0 1.3.x): the mail
/// headers, the vCard, the iCalendar event, the Sieve script. The oracle looks at the structure of what came out (the headers a parser finds, the
/// names of the content lines, the text outside the quoted strings), not at the text that the code wrote. A place that refuses the text (an
/// exception, a message of the validator) is as good as one that makes it harmless; one that lets it through is a hole.
/// </summary>
public sealed class InjectionTests
{
    private const string Marker = "INJECTED";

    public static TheoryData<string> Ids() => InjectionVectors.Ids();

    private static MailAddressInfo Alice => new("Alice", "alice@vinette.test");

    private static OutgoingMessage Message(string text, string? fileName = null, string? messageId = null) => new(
        new MailAddressInfo(text, "alice@vinette.test"),
        [new MailAddressInfo(text, "bob@vinette.test")],
        [new MailAddressInfo(text, "carol@vinette.test")],
        [],
        text,
        "body\r\n" + text,
        null,
        fileName is null ? [] : [new OutgoingAttachment(fileName, "text/plain", new byte[] { 1, 2, 3 })],
        text,
        [text],
        messageId);

    private static IEnumerable<Header> AllHeaders(MimeEntity entity)
    {
        foreach (var header in entity.Headers)
        {
            yield return header;
        }

        if (entity is Multipart multipart)
        {
            foreach (var part in multipart)
            {
                foreach (var header in AllHeaders(part))
                {
                    yield return header;
                }
            }
        }
    }

    private static IEnumerable<Header> AllHeaders(MimeMessage message)
    {
        foreach (var header in message.Headers)
        {
            yield return header;
        }

        if (message.Body is { } body)
        {
            foreach (var header in AllHeaders(body))
            {
                yield return header;
            }
        }
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void No_Text_In_An_Outgoing_Message_Can_Start_A_Header_Or_A_Recipient(string id)
    {
        var vector = InjectionVectors.Get(id);
        var composer = new MimeMessageComposer();
        ComposedMessage composed;
        try
        {
            composed = composer.Compose(Message(vector.Text, vector.Text + ".txt", "<" + vector.Text + "@vinette.test>"));
        }
        catch (ArgumentException)
        {
            return; // refused
        }

        using var stream = new MemoryStream(composed.Raw.ToArray());
        var parsed = MimeMessage.Load(stream, TestContext.Current.CancellationToken);
        var baseline = composer.Compose(Message("plain", "plain.txt", "<plain@vinette.test>"));
        using var baselineStream = new MemoryStream(baseline.Raw.ToArray());
        var plain = MimeMessage.Load(baselineStream, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(AllHeaders(parsed), h => h.Field.Contains("Injected", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(plain.Headers.Select(h => h.Field).OrderBy(f => f, StringComparer.Ordinal), parsed.Headers.Select(h => h.Field).OrderBy(f => f, StringComparer.Ordinal));
        Assert.Empty(parsed.Bcc); // a copy that the user did not ask for
        Assert.Single(parsed.To);
        Assert.Single(parsed.Cc);
        Assert.DoesNotContain(parsed.To.Mailboxes.Concat(parsed.Cc.Mailboxes), m => m.Address.Contains(Marker, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(composed.Envelope.Recipients, r => r.Contains(Marker, StringComparison.OrdinalIgnoreCase));
        Assert.All(parsed.Subject ?? string.Empty, c => Assert.False(char.IsControl(c)));
        if (vector.Literal)
        {
            Assert.Equal(vector.Text, parsed.Subject); // percent and entity coding is text, nobody decodes it
        }
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void An_Attachment_Name_With_A_Line_Break_Is_A_Name_And_Nothing_Else(string id)
    {
        var vector = InjectionVectors.Get(id);
        var composed = new MimeMessageComposer().Compose(Message("plain", vector.Text));
        using var stream = new MemoryStream(composed.Raw.ToArray());
        var parsed = MimeMessage.Load(stream, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(AllHeaders(parsed), h => h.Field.Contains("Injected", StringComparison.OrdinalIgnoreCase));
        var file = parsed.Attachments.OfType<MimePart>().Single();
        Assert.All(file.FileName ?? string.Empty, c => Assert.False(char.IsControl(c)));
        Assert.DoesNotContain('/', file.FileName ?? string.Empty);
    }

    private static readonly HashSet<string> CardProperties = new(StringComparer.Ordinal) { "BEGIN", "VERSION", "PRODID", "UID", "REV", "FN", "N", "EMAIL", "TEL", "ORG", "NOTE", "CATEGORIES", "END" };

    [Theory]
    [MemberData(nameof(Ids))]
    public void No_Text_In_A_Contact_Makes_A_Second_Card_Or_A_Property_Of_Its_Own(string id)
    {
        var vector = InjectionVectors.Get(id);
        ContactInput input = new(
            vector.Text,
            [new ContactEmail("a@example.org", vector.Text), new ContactEmail(vector.Text)],
            [new ContactPhone(vector.Text, vector.Text)],
            vector.Text,
            vector.Text,
            [vector.Text]);
        string card;
        try
        {
            card = VCardCodec.Write("uid-1", input);
        }
        catch (ArgumentException)
        {
            return; // refused
        }

        var lines = InjectionVectors.UnfoldedLines(card).Where(l => l.Length > 0).ToList();
        Assert.Equal(1, lines.Count(l => l.StartsWith("BEGIN:", StringComparison.Ordinal)));
        Assert.Equal(1, lines.Count(l => l.StartsWith("END:", StringComparison.Ordinal)));
        Assert.All(lines, l =>
        {
            var head = InjectionVectors.NameAndParameters(l);
            var parts = head.Split(';');
            Assert.Contains(parts[0], CardProperties);
            Assert.All(parts.Skip(1), p => Assert.Matches("^TYPE=[A-Za-z0-9,-]*$", p)); // the only parameter, made of words
        });
        Assert.Single(VCardCodec.SplitCards(card));
        if (VCardCodec.Parse("c", null, card) is { } contact)
        {
            Assert.Single(contact.Emails, e => e.Value == "a@example.org");
        }
    }

    private static readonly HashSet<string> EventProperties = new(StringComparer.Ordinal)
    {
        "BEGIN", "END", "VERSION", "PRODID", "CALSCALE", "METHOD", "UID", "DTSTAMP", "DTSTART", "DTEND", "CREATED", "LAST-MODIFIED", "SEQUENCE", "SUMMARY", "DESCRIPTION",
        "LOCATION", "RRULE", "TRANSP", "STATUS", "ORGANIZER", "ATTENDEE", "TRIGGER", "ACTION", "CATEGORIES", "TZID", "X-WR-CALNAME", "X-WR-TIMEZONE",
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public void No_Text_In_An_Event_Makes_A_Second_Event_An_Alarm_Or_A_Property_Of_Its_Own(string id)
    {
        var vector = InjectionVectors.Get(id);
        var start = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        CalendarEventInput input = new(vector.Text, vector.Text, vector.Text, start, start.AddHours(1), false, null, "none", 15, ["bob@example.org", vector.Text + "@example.org"], null);
        string text;
        try
        {
            text = ICalCodec.Write("uid-1", input, organizer: "alice@vinette.test");
        }
        catch (ArgumentException)
        {
            return; // refused
        }

        var lines = InjectionVectors.UnfoldedLines(text).Where(l => l.Length > 0).ToList();
        Assert.Equal(1, lines.Count(l => l == "BEGIN:VEVENT"));
        Assert.Equal(1, lines.Count(l => l == "END:VEVENT"));
        Assert.True(lines.Count(l => l == "BEGIN:VALARM") <= 1, "an alarm that the user did not ask for");
        Assert.Equal(lines.Count(l => l == "BEGIN:VALARM"), lines.Count(l => l == "END:VALARM"));
        Assert.All(lines, l =>
        {
            var head = InjectionVectors.NameAndParameters(l);
            Assert.Contains(head.Split(';')[0], EventProperties);
            Assert.DoesNotContain(Marker, head, StringComparison.OrdinalIgnoreCase);
        });
        Assert.DoesNotContain(lines, l => l.StartsWith("ACTION:", StringComparison.Ordinal) && l != "ACTION:DISPLAY");
        Assert.True(lines.Count(l => l.StartsWith("ATTENDEE", StringComparison.Ordinal)) <= 3, "a guest that the user did not name");
        var parsed = ICalCodec.Parse(text);
        Assert.NotNull(parsed);
        Assert.Single(parsed.Events);
    }

    /// <summary>The script without its quoted strings and without its comment lines: what the Sieve interpreter sees as commands.</summary>
    private static string Commands(string script)
    {
        var builder = new StringBuilder();
        var inString = false;
        for (var i = 0; i < script.Length; i++)
        {
            var c = script[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
                builder.Append("\"\"");
            }
            else
            {
                builder.Append(c);
            }
        }

        Assert.False(inString, "a quoted string that is never closed");
        return string.Join('\n', builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(l => !l.StartsWith('#')));
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void No_Text_In_A_Filter_Rule_Becomes_A_Command_Of_The_Script(string id)
    {
        var vector = InjectionVectors.Get(id);
        var rule = new FilterRule(
            vector.Text,
            true,
            true,
            [new FilterCondition(FilterField.Header, vector.Text, FilterOperator.Contains, vector.Text), new FilterCondition(FilterField.Subject, null, FilterOperator.Is, vector.Text)],
            [new FilterAction(FilterActionType.MoveTo, vector.Text), new FilterAction(FilterActionType.Reject, vector.Text), new FilterAction(FilterActionType.ForwardCopy, vector.Text + "@example.org")],
            false);
        var settings = FilterSettings.Empty with
        {
            Rules = [rule],
            Vacation = new Vacation(true, vector.Text, vector.Text, 7, null, null),
            Forwarding = new Forwarding(true, vector.Text + "@example.org", true),
        };
        if (FilterValidator.Check(settings) is not null)
        {
            return; // refused with a message
        }

        var script = SieveScript.Build(settings, "alice@vinette.test");

        Assert.DoesNotContain(Marker, Commands(script), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("discard", Commands(script), StringComparison.Ordinal);
        Assert.NotNull(SieveScript.TryRead(script));
    }

    [Fact]
    public void Percent_Coding_Is_Text_And_Is_Not_Decoded_Twice_By_The_Search()
    {
        var terms = MessageSearch.Terms("%0d%0aX-Injected:%201");

        Assert.Equal(["%0d%0aX-Injected:%201"], terms);
    }
}
