using System.Globalization;
using Vinette.Core.Calendar;

namespace Vinette.Core.Tests;

/// <summary>The people invited to an event of the user's own calendar (VIN-266): written with the organizer, kept through changes, and said in iTIP messages.</summary>
public sealed class ICalGuestsTests
{
    private const string Me = "me@example.org";

    private static CalendarEventInput Input(IReadOnlyList<string>? guests, string title = "Planning") =>
        new(title, string.Empty, string.Empty, DateTimeOffset.Parse("2026-11-20T09:00:00Z", CultureInfo.InvariantCulture), DateTimeOffset.Parse("2026-11-20T10:00:00Z", CultureInfo.InvariantCulture), false, null, "none", Attendees: guests);

    private static CalendarEvent One(string text) => ICalCodec.Parse(text)!.Events.Single(e => e.RecurrenceId is null);

    [Fact]
    public void A_New_Event_With_Guests_Is_Written_With_The_User_As_Organizer_And_Guests_Asked_For_An_Answer()
    {
        var text = ICalCodec.Write("u1", Input(["bob@example.org", "carol@example.org"]), organizer: Me);

        var e = One(text);

        Assert.Equal(Me, e.Organizer!.Address);
        Assert.Equal(["bob@example.org", "carol@example.org"], e.Attendees.Select(a => a.Address));
        Assert.All(e.Attendees, a => Assert.Equal("NEEDS-ACTION", a.PartStat));
        Assert.Contains("RSVP=TRUE", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Event_Without_Guests_Has_No_Organizer()
    {
        var e = One(ICalCodec.Write("u1", Input(null), organizer: Me));

        Assert.Null(e.Organizer);
        Assert.Empty(e.Attendees);
    }

    [Fact]
    public void A_Change_Keeps_The_Answers_Of_Guests_Who_Stay_Adds_New_Ones_And_Drops_The_Others()
    {
        var first = ICalCodec.Write("u1", Input(["bob@example.org", "carol@example.org"]), organizer: Me);
        var answered = ICalCodec.SetAttendeeAnswer(first, Me, "carol@example.org", "ACCEPTED")!;

        var changed = One(ICalCodec.Write("u1", Input(["carol@example.org", "dave@example.org"], "Planning 2"), answered, organizer: Me));

        Assert.Equal("Planning 2", changed.Summary);
        Assert.Equal(["carol@example.org", "dave@example.org"], changed.Attendees.Select(a => a.Address));
        Assert.Equal(["ACCEPTED", "NEEDS-ACTION"], changed.Attendees.Select(a => a.PartStat));
        Assert.Equal(1, changed.Sequence);
        Assert.Equal(Me, changed.Organizer!.Address);
    }

    [Fact]
    public void A_Change_That_Does_Not_Name_Guests_Leaves_Them_As_They_Are()
    {
        var first = ICalCodec.Write("u1", Input(["bob@example.org"]), organizer: Me);

        var changed = One(ICalCodec.Write("u1", Input(null, "Later"), first, organizer: Me));

        Assert.Equal("Later", changed.Summary);
        Assert.Equal(["bob@example.org"], changed.Attendees.Select(a => a.Address));
    }

    [Fact]
    public void An_Empty_List_Takes_All_Guests_And_The_Organizer_Away()
    {
        var first = ICalCodec.Write("u1", Input(["bob@example.org"]), organizer: Me);

        var changed = One(ICalCodec.Write("u1", Input([]), first, organizer: Me));

        Assert.Empty(changed.Attendees);
        Assert.Null(changed.Organizer);
    }

    [Fact]
    public void The_Guests_Of_Someone_Elses_Meeting_Are_Not_Touched()
    {
        var theirs = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:t\r\nSUMMARY:Theirs\r\nDTSTART:20261120T090000Z\r\nDTEND:20261120T100000Z\r\nORGANIZER:mailto:boss@example.org\r\nATTENDEE:mailto:me@example.org\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

        var changed = One(ICalCodec.Write("t", Input(["x@example.org"], "Theirs"), theirs, organizer: Me));

        Assert.Equal("boss@example.org", changed.Organizer!.Address);
        Assert.Equal([Me], changed.Attendees.Select(a => a.Address));
    }

    [Fact]
    public void An_Address_Cannot_Break_Out_Of_Its_Line()
    {
        // The API refuses such an address; the writer still must not let one start another property.
        var text = ICalCodec.Write("u1", Input(["bob@example.org\r\nATTENDEE:mailto:evil@example.org"]), organizer: Me);

        var e = One(text);

        Assert.DoesNotContain(e.Attendees, a => a.Address.Contains("evil", StringComparison.Ordinal) && a.Address != "bob@example.orgATTENDEE:mailto:evil@example.org");
        Assert.Single(e.Attendees);
    }

    [Fact]
    public void A_Request_Lists_Everyone_And_A_Cancellation_Only_Those_It_Is_For()
    {
        var stored = One(ICalCodec.Write("u1", Input(["bob@example.org", "carol@example.org"]), organizer: Me));

        var request = ICalCodec.Parse(ICalCodec.WriteNotice(stored, "REQUEST", stored.Attendees))!;
        var cancel = ICalCodec.Parse(ICalCodec.WriteNotice(stored, "CANCEL", [stored.Attendees[0]]))!;

        Assert.Equal("REQUEST", request.Method);
        Assert.Equal(2, request.Events[0].Attendees.Count);
        Assert.Equal(Me, request.Events[0].Organizer!.Address);
        Assert.Equal("CANCEL", cancel.Method);
        Assert.Equal("CANCELLED", cancel.Events[0].Status);
        Assert.Equal(["bob@example.org"], cancel.Events[0].Attendees.Select(a => a.Address));
    }

    [Fact]
    public void A_Notice_Carries_No_Alarms()
    {
        var withAlarm = Input(["bob@example.org"]) with { ReminderMinutes = 15 };
        var stored = One(ICalCodec.Write("u1", withAlarm, organizer: Me));

        var notice = ICalCodec.WriteNotice(stored, "REQUEST", stored.Attendees);

        Assert.DoesNotContain("VALARM", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Answer_Of_A_Guest_Is_Taken_In_Only_For_The_Organizer_And_A_Guest_Who_Was_Invited()
    {
        var text = ICalCodec.Write("u1", Input(["bob@example.org"]), organizer: Me);

        var taken = ICalCodec.SetAttendeeAnswer(text, Me, "BOB@example.org", "DECLINED");

        Assert.Equal("DECLINED", One(taken!).Attendees[0].PartStat);
        Assert.Null(ICalCodec.SetAttendeeAnswer(text, "other@example.org", "bob@example.org", "DECLINED"));
        Assert.Null(ICalCodec.SetAttendeeAnswer(text, Me, "stranger@example.org", "ACCEPTED"));
        Assert.Null(ICalCodec.SetAttendeeAnswer(taken!, Me, "bob@example.org", "DECLINED"));
        Assert.Null(ICalCodec.SetAttendeeAnswer(text, Me, "bob@example.org", "NEEDS-ACTION"));
    }

    [Theory]
    [InlineData("bob@example.org", true)]
    [InlineData("b.o-b+tag@mail.example.org", true)]
    [InlineData("bob", false)]
    [InlineData("bob@example", false)]
    [InlineData("@example.org", false)]
    [InlineData("bob@", false)]
    [InlineData("a b@example.org", false)]
    [InlineData("<bob@example.org>", false)]
    [InlineData("bob@example.org,carol@example.org", false)]
    [InlineData("bob@@example.org", false)]
    [InlineData("bob@example.org\r\n", false)]
    public void A_Guest_Address_Is_A_Plain_Address(string address, bool valid) =>
        Assert.Equal(valid, CalendarEventInput.IsGuestAddress(address));

    [Fact]
    public void The_Guests_Of_An_Event_Are_Few_And_Different()
    {
        var many = Enumerable.Range(0, CalendarEventInput.MaxGuests + 1).Select(i => $"g{i}@example.org").ToList();

        Assert.False(Input(many).IsValid(out _));
        Assert.True(Input(many.Take(CalendarEventInput.MaxGuests).ToList()).IsValid(out _));
        Assert.False(Input(["a@example.org", "A@example.org"]).IsValid(out _));
    }
}
