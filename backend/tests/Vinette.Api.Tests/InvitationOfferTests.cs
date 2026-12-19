using System.Text;
using Vinette.Api.Calendar;
using Vinette.Core.Mail;
using Vinette.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// What a message with a meeting in it shows (VIN-224): the card is made from the real parser and the mails of <c>fixtures/invitations</c>, without a mail
/// server. What the sender wrote is only ever text here: nothing in it is fetched or run.
/// </summary>
public sealed class InvitationOfferTests
{
    private static readonly MimeMessageParser Parser = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<InvitationDto?> CardAsync(string fixture, SenderCheck? sender = null, bool calendar = true)
    {
        var raw = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", fixture), Token);
        return await CardOfAsync(raw, sender, calendar);
    }

    private static async Task<InvitationDto?> CardOfAsync(byte[] raw, SenderCheck? sender = null, bool calendar = true)
    {
        ParsedMessage parsed;
        using (var stream = new MemoryStream(raw, writable: false))
        {
            parsed = await Parser.ParseAsync(stream, Token);
        }

        var found = await InvitationEndpoints.FindAsync(parsed, raw, Parser, Token);
        return InvitationEndpoints.Offer(found, parsed, "alice@vinette.test", sender ?? SenderCheck.Unknown(), calendar);
    }

    [Fact]
    public async Task An_Invitation_Shows_The_Meeting_In_Utc_With_Its_Repeat_And_People()
    {
        var card = await CardAsync("invitations/request-weekly-berlin.eml");

        Assert.NotNull(card);
        Assert.Equal("request", card.Method);
        Assert.Equal("Planning", card.Title);
        Assert.Equal("Room 4", card.Location);
        Assert.Equal("Weekly planning.\nBring your notes.", card.Description);
        Assert.Equal("2026-10-20T08:00:00Z", card.Start); // 10:00 in Berlin, still summer time
        Assert.Equal("2026-10-20T09:00:00Z", card.End);
        Assert.False(card.AllDay);
        Assert.Equal("custom", card.Repeat); // weekly on Tuesdays, five times: more than "every week"
        Assert.Equal("olga@example.org", card.Organizer!.Address);
        Assert.Equal(2, card.AttendeeCount);
        Assert.Equal("none", card.MyResponse);
        Assert.Equal("accepted", card.Attendees.Single(a => a.Address == "bob@vinette.test").Response);
        Assert.False(card.Updated);
        Assert.True(card.CanRespond);
        Assert.True(card.CanUseCalendar);
        Assert.False(card.OrganizerDiffers);
    }

    [Fact]
    public async Task Whether_The_Calendar_Is_There_Is_Passed_On()
    {
        var card = await CardAsync("invitations/request-weekly-berlin.eml", calendar: false);

        Assert.False(card!.CanUseCalendar);
        Assert.True(card.CanRespond); // the answer is a mail; it needs no calendar
    }

    [Fact]
    public async Task A_Changed_Invitation_Comes_As_An_Attachment_And_Says_It_Was_Changed()
    {
        var card = await CardAsync("invitations/update-request.eml");

        Assert.Equal("request", card!.Method);
        Assert.True(card.Updated);
        Assert.Equal("accepted", card.MyResponse);
        Assert.Equal("2026-10-20T12:00:00Z", card.Start);
    }

    [Fact]
    public async Task A_Called_Off_Meeting_Cannot_Be_Answered()
    {
        var card = await CardAsync("invitations/cancel.eml");

        Assert.Equal("cancel", card!.Method);
        Assert.False(card.CanRespond);
    }

    [Fact]
    public async Task A_Shared_Whole_Day_Event_Is_Found_By_The_Name_Of_Its_File()
    {
        var card = await CardAsync("invitations/publish-allday.eml");

        Assert.Equal("publish", card!.Method);
        Assert.True(card.AllDay);
        Assert.Equal("2026-12-24", card.Start);
        Assert.Equal("2026-12-26", card.End);
        Assert.Null(card.Organizer);
        Assert.False(card.CanRespond);
    }

    [Fact]
    public async Task The_Answer_Goes_To_The_Organizer_And_The_Card_Says_When_That_Is_Not_The_Sender()
    {
        var card = await CardAsync("invitations/other-organizer.eml");

        Assert.True(card!.CanRespond);
        Assert.True(card.OrganizerDiffers);
        Assert.Equal("olga@example.org", card.Organizer!.Address);
    }

    [Fact]
    public async Task With_No_Organizer_There_Is_Nobody_To_Answer()
    {
        var card = await CardAsync("invitations/no-organizer.eml");

        Assert.Equal("request", card!.Method);
        Assert.False(card.CanRespond);
    }

    [Fact]
    public async Task Somebody_Elses_Answer_Is_Shown_And_Can_Be_Applied_By_The_Organizer()
    {
        var card = await CardAsync("invitations/reply.eml");

        Assert.Equal("reply", card!.Method);
        Assert.True(card.CanRespond); // the reader organizes the meeting and the one who answered is the sender: the answer can be applied (never automatically)
        Assert.Equal("accepted", Assert.Single(card.Attendees).Response);
    }

    [Fact]
    public async Task A_Sender_The_Checks_Call_Suspicious_Cannot_Be_Answered()
    {
        var card = await CardAsync("invitations/suspicious-sender.eml", new SenderCheck(SenderVerdict.Suspicious, "example.org"));

        Assert.NotNull(card);
        Assert.False(card.CanRespond);
    }

    [Fact]
    public async Task Markup_Links_And_Alarms_In_An_Event_Stay_Plain_Text()
    {
        var card = await CardAsync("invitations/hostile.eml");

        Assert.NotNull(card);
        Assert.Equal("<img src=x onerror=alert(1)>Meeting", card.Title); // text: the page shows it as text
        Assert.Equal("javascript:alert(1)", card.Location);
        Assert.Contains("http://evil.example/track.gif", card.Description, StringComparison.Ordinal);
        Assert.DoesNotContain(card.Attendees, a => a.Address.Contains("evil", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Message_Without_A_Meeting_Has_No_Card()
    {
        Assert.Null(await CardAsync("01-plain-ascii.eml"));
        Assert.Null(await CardAsync("21-list-unsubscribe.eml"));
    }

    [Fact]
    public async Task A_Calendar_Part_That_Is_Too_Big_Is_Not_Read()
    {
        var text = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:big\r\nDTSTART:20261024T080000Z\r\nDESCRIPTION:" + new string('x', InvitationEndpoints.MaxBytes) + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var mail = "From: a@example.org\r\nTo: alice@vinette.test\r\nSubject: Big\r\nMIME-Version: 1.0\r\nContent-Type: text/calendar; charset=utf-8; method=REQUEST\r\n\r\n" + text;

        Assert.Null(await CardOfAsync(Encoding.UTF8.GetBytes(mail)));
    }
}
