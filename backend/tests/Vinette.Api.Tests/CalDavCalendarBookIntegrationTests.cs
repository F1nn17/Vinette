using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Calendar;
using Vinette.Api.Configuration;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>The calendar against a real CalDAV server (Radicale): finding the calendar, reading a range with repeats, making, changing and deleting events, what a change keeps, and putting invitations in and out.</summary>
[Integration]
[Collection(RadicaleFixture.CollectionName)]
public sealed class CalDavCalendarBookIntegrationTests(RadicaleFixture radicale)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private sealed class Clients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
    }

    private CalDavCalendarBook Book() =>
        new(new Clients(), Options.Create(new CalendarOptions { Enabled = true, Url = radicale.UrlTemplate }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CalDavCalendarBook>.Instance);

    private static MailCredentials Someone() => new("session", $"user-{Guid.NewGuid():N}@vinette.test", "pw");

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static CalendarEventInput Dentist(string title = "Зубной врач", string repeat = "none", string? zone = null) =>
        new(title, "Взять карточку,\nи снимок; ещё", "Ленина 1", At("2026-11-20T09:00:00"), At("2026-11-20T10:00:00"), false, zone, repeat);

    private static async Task<IReadOnlyList<CalendarEntry>> Month(CalDavCalendarBook book, MailCredentials who) =>
        (await book.RangeAsync(who, At("2026-11-01T00:00:00"), At("2026-12-01T00:00:00"), Utc, 500, null, Token)).Entries;

    [Fact]
    public async Task A_New_User_Gets_A_Calendar_And_Starts_Empty()
    {
        Assert.Empty(await Month(Book(), Someone()));
    }

    [Fact]
    public async Task An_Event_Is_Made_Read_Back_Whole_And_Found_In_Its_Range()
    {
        var book = Book();
        var who = Someone();

        var made = await book.CreateAsync(who, Dentist(), Utc, Token);
        var read = await book.GetAsync(who, made.Id, Utc, Token);
        var entries = await Month(book, who);

        Assert.EndsWith(".ics", made.Id, StringComparison.Ordinal);
        Assert.NotNull(read.ETag);
        Assert.Equal("Зубной врач", read.Master.Summary);
        Assert.Equal("Взять карточку,\nи снимок; ещё", read.Master.Description);
        Assert.Equal("Ленина 1", read.Master.Location);
        Assert.Equal(At("2026-11-20T09:00:00"), read.Master.Start);
        var entry = Assert.Single(entries);
        Assert.Equal(made.Id, entry.Id);
        Assert.Equal(At("2026-11-20T10:00:00"), entry.Occurrence.End);
    }

    private async Task MakeCalendarAsync(MailCredentials who, string name)
    {
        const string body = """<?xml version="1.0" encoding="utf-8"?><D:mkcol xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:set><D:prop><D:resourcetype><D:collection/><C:calendar/></D:resourcetype><D:displayname>{0}</D:displayname><C:supported-calendar-component-set><C:comp name="VEVENT"/></C:supported-calendar-component-set></D:prop></D:set></D:mkcol>""";
        _ = await Month(Book(), who); // makes the user's space on the server (and its first calendar)
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), radicale.UrlTemplate.Replace("{user}", Uri.EscapeDataString(who.Address), StringComparison.Ordinal) + name + "/")
        {
            Content = new StringContent(string.Format(CultureInfo.InvariantCulture, body, name), System.Text.Encoding.UTF8, "application/xml"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(who.Address + ":" + who.Password)));
        using var response = await http.SendAsync(request, Token);
        Assert.True(response.IsSuccessStatusCode, $"MKCOL {name}: {(int)response.StatusCode}");
    }

    [Fact]
    public async Task Several_Calendars_Are_Listed_Events_Go_Into_The_Chosen_One_And_A_Range_Can_Ask_For_Some()
    {
        var who = Someone();
        await MakeCalendarAsync(who, "home");
        await MakeCalendarAsync(who, "work");
        var book = Book();

        var calendars = await book.CalendarsAsync(who, Token);
        var inWork = await book.CreateAsync(who, Dentist("Работа") with { Calendar = "work" }, Utc, Token);
        var inHome = await book.CreateAsync(who, Dentist("Дом") with { Calendar = "home" }, Utc, Token);
        var all = await Month(book, who);
        var onlyWork = (await book.RangeAsync(who, At("2026-11-01T00:00:00"), At("2026-12-01T00:00:00"), Utc, 500, ["work"], Token)).Entries;
        var read = await book.GetAsync(who, inWork.Id, Utc, Token);

        Assert.Equal(["calendar", "home", "work"], calendars.Select(c => c.Id).Order(StringComparer.Ordinal));
        Assert.NotEqual(inWork.Id, inHome.Id);
        Assert.Equal(2, all.Count);
        Assert.Equal("Работа", Assert.Single(onlyWork).Occurrence.Event.Summary);
        Assert.Equal("work", Assert.Single(onlyWork).Calendar);
        Assert.Equal("Работа", read.Master.Summary);
    }

    [Fact]
    public async Task A_Range_Says_It_Is_Cut_Short_When_The_Steps_For_Opening_Series_Run_Out()
    {
        var who = Someone();
        var input = Dentist("Каждый день", "daily") with { Start = At("2026-11-01T09:00:00"), End = At("2026-11-01T10:00:00") };
        _ = await Book().CreateAsync(who, input, Utc, Token);
        var from = At("2026-11-01T00:00:00");
        var to = At("2026-12-01T00:00:00");

        var enough = await Book().RangeAsync(who, from, to, Utc, 500, null, Token);
        var tight = await new CalDavCalendarBook(new Clients(), Options.Create(new CalendarOptions { Enabled = true, Url = radicale.UrlTemplate, MaxExpansionSteps = 5 }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CalDavCalendarBook>.Instance)
            .RangeAsync(who, from, to, Utc, 500, null, Token);

        Assert.False(enough.Truncated);
        Assert.Equal(30, enough.Entries.Count);
        Assert.True(tight.Truncated);
        Assert.True(tight.Entries.Count < 30);
    }

    [Fact]
    public async Task Only_Events_In_The_Range_Come_Back()
    {
        var book = Book();
        var who = Someone();
        _ = await book.CreateAsync(who, Dentist(), Utc, Token);
        _ = await book.CreateAsync(who, Dentist("Декабрь") with { Start = At("2026-12-10T09:00:00"), End = At("2026-12-10T10:00:00") }, Utc, Token);

        var november = await Month(book, who);
        var december = (await book.RangeAsync(who, At("2026-12-01T00:00:00"), At("2027-01-01T00:00:00"), Utc, 500, null, Token)).Entries;

        Assert.Equal("Зубной врач", Assert.Single(november).Occurrence.Event.Summary);
        Assert.Equal("Декабрь", Assert.Single(december).Occurrence.Event.Summary);
    }

    [Fact]
    public async Task A_Series_Gives_Its_Times_In_The_Range_And_Keeps_Its_Hour_Through_The_Clocks_Going_Back()
    {
        var book = Book();
        var who = Someone();
        // Monday 10:00 in Berlin from 2026-10-19 (08:00 UTC); the clocks go back on 2026-10-25.
        var input = Dentist("Планёрка", "weekly", "Europe/Berlin") with { Start = At("2026-10-19T08:00:00"), End = At("2026-10-19T09:00:00") };
        _ = await book.CreateAsync(who, input, Utc, Token);

        var entries = (await book.RangeAsync(who, At("2026-10-19T00:00:00"), At("2026-11-03T00:00:00"), Utc, 500, null, Token)).Entries;

        Assert.Equal(
            ["2026-10-19T08:00", "2026-10-26T09:00", "2026-11-02T09:00"],
            entries.Select(e => e.Occurrence.Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture)));
        Assert.All(entries, e => Assert.True(e.Occurrence.Repeating));
    }

    [Fact]
    public async Task A_Whole_Day_Event_Is_Kept_As_Dates()
    {
        var book = Book();
        var who = Someone();
        var input = new CalendarEventInput("Отпуск", string.Empty, string.Empty, At("2026-11-24T00:00:00"), At("2026-11-26T00:00:00"), true, null, "none");

        var made = await book.CreateAsync(who, input, Utc, Token);
        var entry = Assert.Single(await Month(book, who));

        Assert.True(made.Master.AllDay);
        Assert.Equal(At("2026-11-24T00:00:00"), entry.Occurrence.Start);
        Assert.Equal(At("2026-11-26T00:00:00"), entry.Occurrence.End);
    }

    [Fact]
    public async Task A_Change_Keeps_What_Vinette_Does_Not_Show_And_Moves_The_Version_On()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Dentist(), Utc, Token);

        // Another program adds an alarm and an attendee to the event on the server.
        var withAlarm = made.Text.Replace("END:VEVENT", "ATTENDEE;PARTSTAT=ACCEPTED:mailto:friend@example.org\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nDESCRIPTION:Alarm text\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT", StringComparison.Ordinal);
        var current = await book.GetAsync(who, made.Id, Utc, Token);
        await PutRawAsync(who, made.Id, withAlarm);
        var stored = await book.GetAsync(who, made.Id, Utc, Token);

        var changed = await book.UpdateAsync(who, made.Id, Dentist("Перенесено"), stored.ETag, Utc, Token);
        var after = await book.GetAsync(who, made.Id, Utc, Token);

        Assert.NotEqual(current.ETag, stored.ETag);
        Assert.Equal("Перенесено", after.Master.Summary);
        Assert.Contains("TRIGGER:-PT15M", after.Text, StringComparison.Ordinal);
        Assert.Contains("friend@example.org", after.Text, StringComparison.Ordinal);
        Assert.Equal(1, after.Master.Sequence);
        Assert.NotEqual(stored.ETag, changed.ETag);
    }

    [Fact]
    public async Task A_Change_Started_From_An_Old_Version_Is_Refused_And_Overwrites_Nothing()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Dentist(), Utc, Token);
        var old = made.ETag;
        _ = await book.UpdateAsync(who, made.Id, Dentist("Первое изменение"), old, Utc, Token);

        _ = await Assert.ThrowsAsync<CalendarEventChangedException>(() => book.UpdateAsync(who, made.Id, Dentist("Второе"), old, Utc, Token));
        _ = await Assert.ThrowsAsync<CalendarEventChangedException>(() => book.DeleteAsync(who, made.Id, old, Token));

        Assert.Equal("Первое изменение", (await book.GetAsync(who, made.Id, Utc, Token)).Master.Summary);
    }

    [Fact]
    public async Task An_Event_Is_Deleted_And_Then_Is_Not_Found()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Dentist(), Utc, Token);

        await book.DeleteAsync(who, made.Id, made.ETag, Token);

        _ = await Assert.ThrowsAsync<CalendarEventNotFoundException>(() => book.GetAsync(who, made.Id, Utc, Token));
        _ = await Assert.ThrowsAsync<CalendarEventNotFoundException>(() => book.DeleteAsync(who, made.Id, null, Token));
        Assert.Empty(await Month(book, who));
    }

    // ----- one occurrence of a series and reminders (VIN-262, VIN-263) -----

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    /// <summary>Monday 10:00 in Berlin, six times from 2026-11-02, with a reminder 30 minutes before.</summary>
    private static CalendarEventInput Weekly(string title = "Планёрка", int? reminder = 30) =>
        new(title, string.Empty, string.Empty, At("2026-11-02T09:00:00"), At("2026-11-02T09:30:00"), false, "Europe/Berlin", "weekly", reminder);

    private static string Hours(CalendarEntry e) => e.Occurrence.Start.UtcDateTime.ToString("MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_Reminder_Is_Stored_And_Read_Back_In_The_Range_And_The_Event()
    {
        var book = Book();
        var who = Someone();

        var made = await book.CreateAsync(who, Weekly(), Berlin, Token);
        var entry = (await Month(book, who))[0];

        Assert.Equal(30, made.Master.ReminderMinutes);
        Assert.Equal(30, (await book.GetAsync(who, made.Id, Berlin, Token)).Master.ReminderMinutes);
        Assert.Equal(30, entry.Occurrence.Event.ReminderMinutes);
    }

    [Fact]
    public async Task One_Occurrence_Is_Changed_Then_Left_Out_While_The_Rest_Of_The_Series_Stays()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Weekly(), Berlin, Token);
        var second = At("2026-11-09T09:00:00");

        var view = await book.GetOccurrenceAsync(who, made.Id, second, Berlin, Token);
        var changed = await book.UpdateOccurrenceAsync(who, made.Id, second, OccurrenceScope.This, Weekly("Перенесено") with { Start = At("2026-11-09T14:00:00"), End = At("2026-11-09T14:30:00"), Repeat = "keep" }, made.ETag, Berlin, Token);
        var afterChange = (await Month(book, who)).Select(Hours).Take(3).ToList();
        _ = await book.GetOccurrenceAsync(who, made.Id, second, Berlin, Token);
        await book.DeleteOccurrenceAsync(who, made.Id, second, OccurrenceScope.This, changed.ETag, Berlin, Token);
        var afterLeaving = (await Month(book, who)).Select(Hours).ToList();

        Assert.Equal(second, view.Master.Start);
        Assert.Equal(["11-02T09:00", "11-09T14:00", "11-16T09:00"], afterChange);
        Assert.Equal(["11-02T09:00", "11-16T09:00", "11-23T09:00", "11-30T09:00"], afterLeaving);
        _ = await Assert.ThrowsAsync<CalendarOccurrenceNotFoundException>(() => book.GetOccurrenceAsync(who, made.Id, second, Berlin, Token));
    }

    [Fact]
    public async Task A_Change_Of_One_Occurrence_Started_From_An_Old_Version_Is_Refused()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Weekly(), Berlin, Token);
        _ = await book.UpdateAsync(who, made.Id, Weekly("Другое") with { Repeat = "keep" }, made.ETag, Berlin, Token);

        _ = await Assert.ThrowsAsync<CalendarEventChangedException>(() => book.UpdateOccurrenceAsync(who, made.Id, At("2026-11-09T09:00:00"), OccurrenceScope.This, Weekly() with { Repeat = "keep" }, made.ETag, Berlin, Token));
        _ = await Assert.ThrowsAsync<CalendarEventChangedException>(() => book.DeleteOccurrenceAsync(who, made.Id, At("2026-11-09T09:00:00"), OccurrenceScope.Following, made.ETag, Berlin, Token));
    }

    [Fact]
    public async Task This_And_The_Following_Make_A_New_Event_And_End_The_Old_One_Before_It()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Weekly(), Berlin, Token);

        var later = await book.UpdateOccurrenceAsync(who, made.Id, At("2026-11-16T09:00:00"), OccurrenceScope.Following, Weekly("Новая планёрка") with { Start = At("2026-11-16T11:00:00"), End = At("2026-11-16T11:30:00"), Repeat = "keep" }, made.ETag, Berlin, Token);
        var entries = await Month(book, who);

        Assert.NotEqual(made.Id, later.Id);
        Assert.Equal(["11-02T09:00", "11-09T09:00", "11-16T11:00", "11-23T11:00", "11-30T11:00"], entries.Select(Hours));
        Assert.Equal(["Планёрка", "Планёрка", "Новая планёрка", "Новая планёрка", "Новая планёрка"], entries.Select(e => e.Occurrence.Event.Summary));
        Assert.Equal(2, entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task This_And_The_Following_From_The_First_Time_Delete_The_Whole_Event_Otherwise_End_It()
    {
        var book = Book();
        var who = Someone();
        var ended = await book.CreateAsync(who, Weekly(), Berlin, Token);
        var whole = await book.CreateAsync(who, Weekly("Целиком"), Berlin, Token);

        await book.DeleteOccurrenceAsync(who, ended.Id, At("2026-11-16T09:00:00"), OccurrenceScope.Following, ended.ETag, Berlin, Token);
        await book.DeleteOccurrenceAsync(who, whole.Id, At("2026-11-02T09:00:00"), OccurrenceScope.Following, null, Berlin, Token);

        Assert.Equal(["11-02T09:00", "11-09T09:00"], (await Month(book, who)).Select(Hours));
        _ = await Assert.ThrowsAsync<CalendarEventNotFoundException>(() => book.GetAsync(who, whole.Id, Berlin, Token));
    }

    [Fact]
    public async Task A_Time_The_Series_Does_Not_Have_Changes_Nothing_On_The_Server()
    {
        var book = Book();
        var who = Someone();
        var made = await book.CreateAsync(who, Weekly(), Berlin, Token);
        var notATime = At("2026-11-10T09:00:00");

        _ = await Assert.ThrowsAsync<CalendarOccurrenceNotFoundException>(() => book.UpdateOccurrenceAsync(who, made.Id, notATime, OccurrenceScope.This, Weekly() with { Repeat = "keep" }, null, Berlin, Token));
        _ = await Assert.ThrowsAsync<CalendarOccurrenceNotFoundException>(() => book.UpdateOccurrenceAsync(who, made.Id, notATime, OccurrenceScope.Following, Weekly() with { Repeat = "keep" }, null, Berlin, Token));
        _ = await Assert.ThrowsAsync<CalendarOccurrenceNotFoundException>(() => book.DeleteOccurrenceAsync(who, made.Id, notATime, OccurrenceScope.This, null, Berlin, Token));

        Assert.Equal(made.ETag, (await book.GetAsync(who, made.Id, Berlin, Token)).ETag);
    }

    private static CalendarEvent Invitation(int sequence = 0, string summary = "Kick-off") =>
        ICalCodec.Parse(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:meet-1\r\n" + $"SEQUENCE:{sequence}\r\nSUMMARY:{summary}\r\n"
            + "DTSTART:20261120T090000Z\r\nDTEND:20261120T100000Z\r\nORGANIZER;CN=Olga:mailto:olga@example.org\r\nATTENDEE:mailto:me@example.org\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")!.Events[0];

    [Fact]
    public async Task An_Invitation_Goes_Into_The_Calendar_Once_And_A_Newer_Version_Takes_Its_Place()
    {
        var book = Book();
        var who = Someone();

        Assert.Equal(InvitationSaved.Saved, await book.SaveInvitationAsync(who, Invitation(), "me@example.org", "ACCEPTED", Token));
        Assert.Equal(InvitationSaved.Saved, await book.SaveInvitationAsync(who, Invitation(1, "Kick-off (moved)"), "me@example.org", "TENTATIVE", Token));

        var entry = Assert.Single(await Month(book, who));
        Assert.Equal("Kick-off (moved)", entry.Occurrence.Event.Summary);
        Assert.Equal("TENTATIVE", entry.Occurrence.Event.Attendees.Single(a => a.Address == "me@example.org").PartStat);
        Assert.Equal("olga@example.org", entry.Occurrence.Event.Organizer!.Address);
    }

    [Fact]
    public async Task A_Meeting_Another_Program_Put_In_Is_Replaced_Not_Doubled()
    {
        var book = Book();
        var who = Someone();
        await PutRawAsync(who, "from-phone.ics", ICalCodec.WriteInvited(Invitation(0, "On the phone"), "me@example.org", "ACCEPTED"));

        Assert.Equal(InvitationSaved.Saved, await book.SaveInvitationAsync(who, Invitation(1, "Kick-off (moved)"), "me@example.org", "ACCEPTED", Token));

        Assert.Equal("Kick-off (moved)", Assert.Single(await Month(book, who)).Occurrence.Event.Summary);
    }

    [Fact]
    public async Task A_Meeting_Is_Taken_Out_By_Its_Uid_Whoever_Put_It_In()
    {
        var book = Book();
        var who = Someone();
        // The meeting was put into the calendar by another program, under its own name.
        await PutRawAsync(who, "from-phone.ics", ICalCodec.WriteInvited(Invitation(2, "On the phone"), "me@example.org", "ACCEPTED"));
        Assert.Single(await Month(book, who));

        Assert.True(await book.RemoveByUidAsync(who, "meet-1", Token));

        Assert.Empty(await Month(book, who));
        Assert.True(await book.RemoveByUidAsync(who, "meet-1", Token)); // nothing left to remove: still fine
    }

    [Fact]
    public async Task A_Calendar_That_Is_Not_Set_Up_Takes_Nothing()
    {
        var off = new CalDavCalendarBook(new Clients(), Options.Create(new CalendarOptions { Enabled = false }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CalDavCalendarBook>.Instance);

        Assert.Equal(InvitationSaved.NoCalendar, await off.SaveInvitationAsync(Someone(), Invitation(), "me@example.org", "ACCEPTED", Token));
        _ = await Assert.ThrowsAsync<CalendarUnavailableException>(() => Month(off, Someone()));
    }

    [Fact]
    public async Task A_Wrong_Password_Is_Said_To_Be_An_Unavailable_Calendar()
    {
        // Radicale of the fixture takes any login; a server that does not is imitated by one that is not there.
        var gone = new CalDavCalendarBook(new Clients(), Options.Create(new CalendarOptions { Enabled = true, Url = "http://127.0.0.1:1/{user}/", Timeout = TimeSpan.FromSeconds(2) }), new MemoryCache(new MemoryCacheOptions()), NullLogger<CalDavCalendarBook>.Instance);

        _ = await Assert.ThrowsAsync<CalendarUnavailableException>(() => Month(gone, Someone()));
        Assert.Equal(InvitationSaved.Failed, await gone.SaveInvitationAsync(Someone(), Invitation(), "me@example.org", "ACCEPTED", Token));
        Assert.False(await gone.RemoveByUidAsync(Someone(), "meet-1", Token));
    }

    /// <summary>Writes an event straight to the server, as another program would.</summary>
    private async Task PutRawAsync(MailCredentials who, string name, string text)
    {
        using var http = new HttpClient();
        var calendarUrl = await FindCalendarAsync(who);
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(calendarUrl, Uri.EscapeDataString(name[(name.IndexOf(':', StringComparison.Ordinal) + 1)..])))
        {
            Content = new StringContent(text, System.Text.Encoding.UTF8, "text/calendar"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(who.Address + ":" + who.Password)));
        using var response = await http.SendAsync(request, Token);
        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
    }

    /// <summary>The calendar of the user on the server: Radicale keeps it at <c>/{user}/calendar/</c> when Vinette made it.</summary>
    private async Task<Uri> FindCalendarAsync(MailCredentials who)
    {
        var root = new Uri(radicale.UrlTemplate.Replace("{user}", Uri.EscapeDataString(who.Address), StringComparison.Ordinal));
        _ = await Month(Book(), who); // makes sure it exists
        return new Uri(root, "calendar/");
    }
}
