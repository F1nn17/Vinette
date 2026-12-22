using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Mail;
using Vinette.Core.Authentication;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>The calendar endpoints through the real application with a stand-in for the CalDAV server: the shapes, the refusals and what is written to the audit log.</summary>
public sealed class CalendarApiTests : IDisposable
{
    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
    }

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }
    }

    private sealed class FakeBook : ICalendarBook
    {
        public bool Enabled { get; set; } = true;

        public bool Down { get; set; }

        /// <summary>Whether the book says its answer was cut short (the steps for opening series ran out).</summary>
        public bool Truncate { get; set; }

        public Dictionary<string, StoredEvent> Items { get; } = [];

        public CalendarEventInput? LastInput { get; private set; }

        public string? LastEtag { get; private set; }

        public TimeZoneInfo? LastZone { get; private set; }

        private int counter;

        private void Check()
        {
            if (Down)
            {
                throw new CalendarUnavailableException("down");
            }
        }

        public IReadOnlyCollection<string>? LastCalendars { get; private set; }

        public Task<IReadOnlyList<CalendarInfo>> CalendarsAsync(MailCredentials credentials, CancellationToken cancellationToken)
        {
            Check();
            return Task.FromResult<IReadOnlyList<CalendarInfo>>([new CalendarInfo("work", "Work", "#2255aa"), new CalendarInfo("home", "Home", string.Empty)]);
        }

        public Task<CalendarRange> RangeAsync(MailCredentials credentials, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, TimeZoneInfo zone, int max, IReadOnlyCollection<string>? calendars, CancellationToken cancellationToken)
        {
            Check();
            LastZone = zone;
            LastCalendars = calendars;
            var file = ICalCodec.Parse(
                "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:a\r\nSUMMARY:Dentist\r\nLOCATION:Main St\r\nDTSTART:20261120T090000Z\r\nDTEND:20261120T100000Z\r\nEND:VEVENT\r\n"
                + "BEGIN:VEVENT\r\nUID:b\r\nSUMMARY:Holiday\r\nSTATUS:TENTATIVE\r\nDTSTART;VALUE=DATE:20261121\r\nDTEND;VALUE=DATE:20261123\r\nEND:VEVENT\r\n"
                + "BEGIN:VEVENT\r\nUID:c\r\nSUMMARY:Standup\r\nDTSTART:20261120T080000Z\r\nDTEND:20261120T081500Z\r\nRRULE:FREQ=DAILY;COUNT=3\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")!;
            var entries = ICalCodec.Expand(file.Events, rangeStart, rangeEnd, max).Select(o => new CalendarEntry("work:" + o.Event.Uid + ".ics", "\"1\"", o, "work")).Where(e => calendars is null || calendars.Contains(e.Calendar)).ToList();
            return Task.FromResult(new CalendarRange(entries, Truncate));
        }

        public Task<StoredEvent> GetAsync(MailCredentials credentials, string id, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            Check();
            return Task.FromResult(Items.GetValueOrDefault(id) ?? throw new CalendarEventNotFoundException());
        }

        public Task<StoredEvent> CreateAsync(MailCredentials credentials, CalendarEventInput input, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            Check();
            LastInput = input;
            var id = $"e{++counter}.ics";
            var made = Make(id, "\"1\"", input, credentials.Address);
            Items[id] = made;
            return Task.FromResult(made);
        }

        public Task<StoredEvent> UpdateAsync(MailCredentials credentials, string id, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            Check();
            LastInput = input;
            LastEtag = etag;
            var old = Items.GetValueOrDefault(id) ?? throw new CalendarEventNotFoundException();
            if (etag is not null && etag != old.ETag)
            {
                throw new CalendarEventChangedException();
            }

            var changed = Make(id, "\"2\"", input, credentials.Address, old.Text);
            Items[id] = changed;
            return Task.FromResult(changed);
        }

        public string? LastScope { get; private set; }

        public DateTimeOffset? LastOccurrence { get; private set; }

        public Task<StoredEvent> GetOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            Check();
            var stored = Items.GetValueOrDefault(id) ?? throw new CalendarEventNotFoundException();
            var view = ICalCodec.OccurrenceView(stored.Text, occurrence, zone) ?? throw new CalendarOccurrenceNotFoundException();
            return Task.FromResult(stored with { Master = view });
        }

        public Task<StoredEvent> UpdateOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            Check();
            LastInput = input;
            LastEtag = etag;
            LastScope = scope.ToString();
            LastOccurrence = occurrence;
            var old = Items.GetValueOrDefault(id) ?? throw new CalendarEventNotFoundException();
            if (etag is not null && etag != old.ETag)
            {
                throw new CalendarEventChangedException();
            }

            if (scope == OccurrenceScope.This)
            {
                var text = ICalCodec.ChangeOccurrence(old.Text, occurrence, input, zone) ?? throw new CalendarOccurrenceNotFoundException();
                var changed = new StoredEvent(id, "\"2\"", ICalCodec.OccurrenceView(text, occurrence, zone)!, text);
                Items[id] = changed;
                return Task.FromResult(changed);
            }

            var newUid = "new" + ++counter;
            var split = ICalCodec.SplitFrom(old.Text, occurrence, input, newUid, zone) ?? throw new CalendarOccurrenceNotFoundException();
            Items[id] = new StoredEvent(id, "\"2\"", ICalCodec.Parse(split.OldText, zone)!.Events[0], split.OldText);
            var made = new StoredEvent(newUid + ".ics", "\"1\"", ICalCodec.Parse(split.NewText, zone)!.Events[0], split.NewText);
            Items[made.Id] = made;
            return Task.FromResult(made);
        }

        public Task DeleteOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            Check();
            LastScope = scope.ToString();
            LastOccurrence = occurrence;
            var old = Items.GetValueOrDefault(id) ?? throw new CalendarEventNotFoundException();
            if (etag is not null && etag != old.ETag)
            {
                throw new CalendarEventChangedException();
            }

            var text = (scope == OccurrenceScope.This ? ICalCodec.RemoveOccurrence(old.Text, occurrence, zone) : ICalCodec.EndSeriesBefore(old.Text, occurrence, zone)) ?? throw new CalendarOccurrenceNotFoundException();
            Items[id] = new StoredEvent(id, "\"2\"", ICalCodec.Parse(text, zone)!.Events[0], text);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken)
        {
            Check();
            var old = Items.GetValueOrDefault(id) ?? throw new CalendarEventNotFoundException();
            if (etag is not null && etag != old.ETag)
            {
                throw new CalendarEventChangedException();
            }

            _ = Items.Remove(id);
            return Task.CompletedTask;
        }

        public Task<InvitationSaved> SaveInvitationAsync(MailCredentials credentials, CalendarEvent invitation, string myAddress, string partStat, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> ApplyReplyAsync(MailCredentials credentials, string uid, string attendee, string partStat, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RemoveByUidAsync(MailCredentials credentials, string uid, CancellationToken cancellationToken) => throw new NotSupportedException();

        private static StoredEvent Make(string id, string etag, CalendarEventInput input, string organizer, string? existing = null)
        {
            var text = ICalCodec.Write(id, input, existing, organizer: organizer);
            return new StoredEvent(id, etag, ICalCodec.Parse(text)!.Events[0], text);
        }
    }

    private sealed class Outgoing : IOutgoingMail
    {
        public List<ComposedMessage> Sent { get; } = [];

        public List<string> Refuse { get; } = [];

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken)
        {
            if (message.Envelope.Recipients.Any(r => Refuse.Contains(r, StringComparer.OrdinalIgnoreCase)))
            {
                throw new MailRejectedException(SendRejection.Recipient, "refused");
            }

            Sent.Add(message);
            return Task.FromResult(new SendOutcome(message, SentCopyOutcome.Saved, null));
        }
    }

    private readonly FakeBook book = new();
    private readonly Outgoing outgoing = new();
    private readonly Recorder audit = new();
    private readonly WebApplicationFactory<Program> factory;

    public CalendarApiTests() =>
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
                services.RemoveAll<ICalendarBook>();
                services.AddSingleton<ICalendarBook>(book);
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
                services.RemoveAll<IOutgoingMail>();
                services.AddSingleton<IOutgoingMail>(outgoing);
            }));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private sealed record User(HttpClient Http, string Session);

    private async Task<User> SignInAsync()
    {
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = "alice@vinette.test", password = "pw", rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(User user, HttpMethod method, string url, object? body = null)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static object Body(string title = "Dentist", string start = "2026-11-20T09:00:00Z", string end = "2026-11-20T10:00:00Z", bool allDay = false, string repeat = "none", string? etag = null, string? timeZone = null, int? reminderMinutes = null, string? scope = null, string? occurrence = null) => new
    {
        title,
        description = "Bring the card",
        location = "Main St 1",
        start,
        end,
        allDay,
        timeZone,
        repeat,
        etag,
        reminderMinutes,
        scope,
        occurrence,
    };

    private const string Range = "/api/v1/calendar/events?from=2026-11-01T00:00:00Z&to=2026-12-01T00:00:00Z";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Client_Is_Told_Whether_There_Is_A_Calendar(bool enabled)
    {
        book.Enabled = enabled;
        var user = await SignInAsync();

        var (_, me) = await CallAsync(user, HttpMethod.Get, "/api/v1/me");

        Assert.Equal(enabled, me.GetProperty("canUseCalendar").GetBoolean());
    }

    [Fact]
    public async Task The_Calendar_Needs_A_Session()
    {
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var response = await http.GetAsync(new Uri(Range, UriKind.Relative), Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Where_The_Calendar_Is_Not_Set_Up_Every_Call_Says_So()
    {
        book.Enabled = false;
        var user = await SignInAsync();

        var (list, body) = await CallAsync(user, HttpMethod.Get, Range);
        var (create, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body());

        Assert.Equal(HttpStatusCode.NotFound, list);
        Assert.Equal("calendar_disabled", body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, create);
    }

    [Fact]
    public async Task A_Range_Says_It_Is_Cut_Short_When_The_Server_Says_So_Though_Few_Items_Come_Back()
    {
        book.Truncate = true;
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Get, Range);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("truncated").GetBoolean());
        Assert.NotEmpty(body.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_Range_Lists_The_Times_Earliest_First_With_Whole_Days_As_Dates()
    {
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Get, Range + "&timeZone=Europe/Berlin");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("truncated").GetBoolean());
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Standup", "Dentist", "Holiday", "Standup", "Standup"], items.Select(i => i.GetProperty("title").GetString()));
        var dentist = items[1];
        Assert.Equal("2026-11-20T09:00:00Z", dentist.GetProperty("start").GetString());
        Assert.Equal("Main St", dentist.GetProperty("location").GetString());
        Assert.False(dentist.GetProperty("allDay").GetBoolean());
        Assert.True(items[0].GetProperty("repeating").GetBoolean());
        var holiday = items[2];
        Assert.Equal("2026-11-21", holiday.GetProperty("start").GetString());
        Assert.Equal("2026-11-23", holiday.GetProperty("end").GetString());
        Assert.True(holiday.GetProperty("allDay").GetBoolean());
        Assert.True(holiday.GetProperty("tentative").GetBoolean());
        Assert.Equal("Europe/Berlin", book.LastZone!.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?from=2026-11-01T00:00:00Z")]
    [InlineData("?from=2026-11-01T00:00:00&to=2026-12-01T00:00:00")] // no offset: it would be read in the zone of the server
    [InlineData("?from=2026-12-01T00:00:00Z&to=2026-11-01T00:00:00Z")]
    [InlineData("?from=2026-01-01T00:00:00Z&to=2026-12-01T00:00:00Z")] // longer than 62 days
    [InlineData("?from=not-a-time&to=2026-12-01T00:00:00Z")]
    public async Task A_Range_Needs_Two_Times_With_An_Offset_Not_Far_Apart(string query)
    {
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/calendar/events" + query);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("bad_request", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_Event_Is_Made_Read_Changed_And_Deleted()
    {
        var user = await SignInAsync();

        var (created, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body(repeat: "weekly", timeZone: "Europe/Berlin"));
        var id = made.GetProperty("id").GetString()!;
        Assert.Equal("Europe/Berlin", book.LastInput!.TimeZone);
        var (read, fetched) = await CallAsync(user, HttpMethod.Get, $"/api/v1/calendar/events/{id}");
        var (changed, after) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body("Dentist, moved", etag: "\"1\""));
        var (deleted, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?etag=%222%22");

        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("weekly", made.GetProperty("repeat").GetString());
        Assert.Equal(HttpStatusCode.OK, read);
        Assert.Equal("Dentist", fetched.GetProperty("title").GetString());
        Assert.Equal("Bring the card", fetched.GetProperty("description").GetString());
        Assert.Equal(HttpStatusCode.OK, changed);
        Assert.Equal("Dentist, moved", after.GetProperty("title").GetString());
        Assert.Equal("\"1\"", book.LastEtag);
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        Assert.Empty(book.Items);
    }

    // ----- one occurrence of a series (VIN-262) and reminders (VIN-263) -----

    private async Task<(User User, string Id)> WithSeriesAsync()
    {
        var user = await SignInAsync();
        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body("Standup", "2026-11-20T09:00:00Z", "2026-11-20T09:30:00Z", repeat: "daily", timeZone: "UTC", reminderMinutes: 15));
        return (user, made.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task A_Range_Names_The_Time_Of_The_Series_Each_Occurrence_Stands_For_And_Its_Reminder()
    {
        var user = await SignInAsync();

        var (_, body) = await CallAsync(user, HttpMethod.Get, Range);

        var items = body.GetProperty("items").EnumerateArray().ToList();
        var series = items.First(i => i.GetProperty("title").GetString() == "Standup");
        Assert.Equal("2026-11-20T08:00:00Z", series.GetProperty("occurrence").GetString());
        Assert.False(items.First(i => i.GetProperty("title").GetString() == "Dentist").TryGetProperty("occurrence", out var single) && single.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task A_Reminder_Is_Written_And_Read_Back()
    {
        var (user, id) = await WithSeriesAsync();

        var (_, read) = await CallAsync(user, HttpMethod.Get, $"/api/v1/calendar/events/{id}");

        Assert.Equal(15, book.Items[id].Master.ReminderMinutes);
        Assert.Equal(15, read.GetProperty("reminderMinutes").GetInt32());
        Assert.False(read.GetProperty("reminderCustom").GetBoolean());
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(40_321)]
    public async Task A_Reminder_Out_Of_Range_Is_Refused(int minutes)
    {
        var user = await SignInAsync();

        var (status, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body(reminderMinutes: minutes));

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task One_Occurrence_Is_Read_Changed_And_Left_Out()
    {
        var (user, id) = await WithSeriesAsync();
        var second = "2026-11-21T09:00:00Z";

        var (readStatus, view) = await CallAsync(user, HttpMethod.Get, $"/api/v1/calendar/events/{id}?occurrence={second}");
        var (changeStatus, changed) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body("Moved", "2026-11-21T11:00:00Z", "2026-11-21T11:30:00Z", repeat: "daily", timeZone: "UTC", etag: "\"1\"", scope: "this", occurrence: second));
        var (leaveStatus, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?scope=this&occurrence=2026-11-22T09:00:00Z&etag=%222%22");

        Assert.Equal(HttpStatusCode.OK, readStatus);
        Assert.Equal("2026-11-21T09:00:00Z", view.GetProperty("start").GetString());
        Assert.Equal("2026-11-21T09:00:00Z", view.GetProperty("occurrence").GetString());
        Assert.Equal("daily", view.GetProperty("repeat").GetString());
        Assert.Equal(HttpStatusCode.OK, changeStatus);
        Assert.Equal("Moved", changed.GetProperty("title").GetString());
        Assert.Equal("This", book.LastScope);
        Assert.Equal(HttpStatusCode.NoContent, leaveStatus);
        Assert.Contains("EXDATE", book.Items[id].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task This_And_The_Following_Make_A_New_Event_And_End_The_Old_One()
    {
        var (user, id) = await WithSeriesAsync();

        var (status, made) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body("Later standup", "2026-11-23T10:00:00Z", "2026-11-23T10:30:00Z", repeat: "keep", timeZone: "UTC", scope: "following", occurrence: "2026-11-23T09:00:00Z"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotEqual(id, made.GetProperty("id").GetString());
        Assert.Equal("Later standup", made.GetProperty("title").GetString());
        Assert.Contains("UNTIL=", book.Items[id].Text, StringComparison.Ordinal);
        Assert.Equal(2, book.Items.Count);
    }

    [Fact]
    public async Task This_And_The_Following_Can_Be_Deleted()
    {
        var (user, id) = await WithSeriesAsync();

        var (status, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?scope=following&occurrence=2026-11-23T09:00:00Z");

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Contains("UNTIL=20261123T085959Z", book.Items[id].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("this", null)] // no time
    [InlineData("following", "rubbish")]
    [InlineData("everything", "2026-11-21T09:00:00Z")]
    public async Task A_Scope_Needs_A_Known_Name_And_A_Time(string scope, string? occurrence)
    {
        var (user, id) = await WithSeriesAsync();

        var (change, _) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body(scope: scope, occurrence: occurrence));
        var (delete, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?scope={scope}&occurrence={occurrence}");

        Assert.Equal(HttpStatusCode.BadRequest, change);
        Assert.Equal(HttpStatusCode.BadRequest, delete);
    }

    [Fact]
    public async Task A_Time_The_Series_Does_Not_Have_Is_Not_Found()
    {
        var (user, id) = await WithSeriesAsync();

        var (read, _) = await CallAsync(user, HttpMethod.Get, $"/api/v1/calendar/events/{id}?occurrence=2026-11-21T09:30:00Z");
        var (change, _) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body(scope: "this", occurrence: "2026-11-21T09:30:00Z"));
        var (delete, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?scope=this&occurrence=2026-11-21T09:30:00Z");

        Assert.Equal(HttpStatusCode.NotFound, read);
        Assert.Equal(HttpStatusCode.NotFound, change);
        Assert.Equal(HttpStatusCode.NotFound, delete);
    }

    [Fact]
    public async Task A_Change_Of_One_Occurrence_Made_Meanwhile_Is_Not_Overwritten()
    {
        var (user, id) = await WithSeriesAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body(etag: "\"0\"", scope: "this", occurrence: "2026-11-21T09:00:00Z", repeat: "daily", timeZone: "UTC"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("calendar_event_changed", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_Whole_Day_Event_Is_Written_With_Dates()
    {
        var user = await SignInAsync();

        var (status, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body("Holiday", "2026-12-24", "2026-12-26", allDay: true));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.True(book.LastInput!.AllDay);
        Assert.Equal("2026-12-24", made.GetProperty("start").GetString());
        Assert.Equal("2026-12-26", made.GetProperty("end").GetString());
    }

    [Theory]
    [InlineData("", "2026-11-20T09:00:00Z", "2026-11-20T10:00:00Z", "none")] // no title
    [InlineData("Dentist", "2026-11-20T10:00:00Z", "2026-11-20T09:00:00Z", "none")] // ends before it starts
    [InlineData("Dentist", "2026-11-20T09:00:00", "2026-11-20T10:00:00", "none")] // no offset
    [InlineData("Dentist", "2026-11-20", "2026-11-21", "none")] // dates for a timed event
    [InlineData("Dentist", "2026-11-20T09:00:00Z", "2026-11-20T10:00:00Z", "hourly")] // unknown repeat
    [InlineData("Dentist", "2026-11-20T09:00:00Z", "2026-11-20T10:00:00Z", "custom")] // a new event has no rule to keep
    public async Task An_Event_Needs_A_Title_Times_That_Fit_And_A_Known_Repeat(string title, string start, string end, string repeat)
    {
        var user = await SignInAsync();

        var (status, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body(title, start, end, repeat: repeat));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(book.Items);
    }

    [Fact]
    public async Task An_Unknown_Time_Zone_Is_Refused()
    {
        var user = await SignInAsync();

        var (status, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body(timeZone: "Nowhere/Land"));

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task A_Change_Made_Meanwhile_Is_Not_Overwritten()
    {
        var user = await SignInAsync();
        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body());
        var id = made.GetProperty("id").GetString()!;

        var (put, putBody) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body("Other", etag: "\"old\""));
        var (delete, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?etag=%22old%22");

        Assert.Equal(HttpStatusCode.Conflict, put);
        Assert.Equal("calendar_event_changed", putBody.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, delete);
        Assert.Single(book.Items);
    }

    [Fact]
    public async Task What_Is_Not_There_Is_Not_Found()
    {
        var user = await SignInAsync();

        var (get, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/calendar/events/nothing.ics");
        var (put, _) = await CallAsync(user, HttpMethod.Put, "/api/v1/calendar/events/nothing.ics", Body());
        var (delete, _) = await CallAsync(user, HttpMethod.Delete, "/api/v1/calendar/events/nothing.ics");
        var (bad, _) = await CallAsync(user, HttpMethod.Get, "/api/v1/calendar/events/..");

        Assert.Equal(HttpStatusCode.NotFound, get);
        Assert.Equal(HttpStatusCode.NotFound, put);
        Assert.Equal(HttpStatusCode.NotFound, delete);
        Assert.Equal(HttpStatusCode.NotFound, bad);
    }

    [Fact]
    public async Task A_Server_That_Is_Down_Is_Said_To_Be_Down()
    {
        book.Down = true;
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Get, Range);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("calendar_unavailable", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_Audit_Log_Knows_That_An_Event_Changed_But_Not_What_It_Holds()
    {
        var user = await SignInAsync();
        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", Body("Secret therapy"));
        var id = made.GetProperty("id").GetString()!;
        _ = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", Body("Secret therapy 2"));
        _ = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}");

        var events = audit.Events.Where(e => e.Type.StartsWith("calendar.", StringComparison.Ordinal)).ToList();
        Assert.Equal(["calendar.create", "calendar.update", "calendar.delete"], events.Select(e => e.Type));
        Assert.All(events, e => Assert.DoesNotContain("Secret", System.Text.Json.JsonSerializer.Serialize(e), StringComparison.Ordinal));
    }

    private static object GuestBody(string[]? attendees, bool? notify, string title = "Planning", string? calendar = null, string? etag = null) => new
    {
        title,
        start = "2026-11-20T09:00:00Z",
        end = "2026-11-20T10:00:00Z",
        allDay = false,
        repeat = "none",
        attendees,
        notify,
        calendar,
        etag,
    };

    private string Wire(int index) => System.Text.Encoding.UTF8.GetString(outgoing.Sent[index].Raw.Span);

    [Fact]
    public async Task The_Calendars_Of_The_User_Are_Listed_And_A_Range_Can_Ask_For_Some()
    {
        var user = await SignInAsync();

        var (status, list) = await CallAsync(user, HttpMethod.Get, "/api/v1/calendar/calendars");
        var (_, range) = await CallAsync(user, HttpMethod.Get, Range + "&calendars=work,%20home");
        var (_, none) = await CallAsync(user, HttpMethod.Get, Range + "&calendars=home");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["work", "home"], list.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        Assert.Equal("#2255aa", list.GetProperty("items")[0].GetProperty("color").GetString());
        Assert.Equal(["home"], book.LastCalendars);
        Assert.Equal("work", range.GetProperty("items")[0].GetProperty("calendar").GetString());
        Assert.Empty(none.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_New_Event_Goes_Into_The_Calendar_Asked_For()
    {
        var user = await SignInAsync();

        var (status, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(null, null, calendar: "home"));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("home", book.LastInput!.Calendar);
    }

    [Fact]
    public async Task Guests_Are_Written_And_Invited_By_Mail_When_The_User_Asks_For_It()
    {
        var user = await SignInAsync();

        var (status, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["bob@example.org", " Carol@Example.org ", "alice@vinette.test", "BOB@example.org"], notify: true));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(2, made.GetProperty("invitesSent").GetInt32());
        Assert.Equal(0, made.GetProperty("invitesFailed").GetInt32());
        Assert.Equal(["bob@example.org", "Carol@Example.org"], book.LastInput!.Attendees);
        Assert.Equal(["bob@example.org", "carol@example.org"], made.GetProperty("guests").EnumerateArray().Select(g => g.GetProperty("address").GetString()!.ToLowerInvariant()));
        Assert.True(made.GetProperty("canInvite").GetBoolean());
        Assert.Equal(2, outgoing.Sent.Count);
        var mail = Wire(0);
        Assert.Contains("method=REQUEST", mail, StringComparison.Ordinal);
        Assert.Contains("ORGANIZER:mailto:alice@vinette.test", Unfolded(mail), StringComparison.Ordinal);
        Assert.Contains("Subject: Invitation: Planning", mail, StringComparison.Ordinal);
        Assert.Equal(["bob@example.org"], outgoing.Sent[0].Envelope.Recipients);
    }

    private static string Unfolded(string text) => System.Text.RegularExpressions.Regex.Replace(text, "=?\r?\n[ \t]", string.Empty);

    [Fact]
    public async Task Without_The_Question_Answered_Yes_Nobody_Is_Mailed()
    {
        var user = await SignInAsync();

        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["bob@example.org"], notify: null));

        Assert.Empty(outgoing.Sent);
        Assert.False(made.TryGetProperty("invitesSent", out var sent) && sent.ValueKind == JsonValueKind.Number);
        Assert.Single(made.GetProperty("guests").EnumerateArray());
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("a b@example.org")]
    [InlineData("<bob@example.org>")]
    public async Task A_Guest_Must_Be_A_Plain_Address(string guest)
    {
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody([guest], notify: true));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("bad_request", body.GetProperty("code").GetString());
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task There_Is_A_Limit_To_How_Many_Are_Invited()
    {
        var user = await SignInAsync();
        var many = Enumerable.Range(0, CalendarEventInput.MaxGuests + 1).Select(i => $"g{i}@example.org").ToArray();

        var (status, _) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(many, notify: true));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task A_Refused_Address_Is_Counted_And_The_Event_Is_Kept_All_The_Same()
    {
        outgoing.Refuse.Add("bob@example.org");
        var user = await SignInAsync();

        var (status, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["bob@example.org", "carol@example.org"], notify: true));

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(1, made.GetProperty("invitesSent").GetInt32());
        Assert.Equal(1, made.GetProperty("invitesFailed").GetInt32());
        Assert.Single(book.Items);
    }

    [Fact]
    public async Task A_Change_Updates_The_Guests_That_Stay_And_Cancels_For_Those_Taken_Off()
    {
        var user = await SignInAsync();
        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["bob@example.org", "carol@example.org"], notify: false));
        var id = made.GetProperty("id").GetString()!;

        var (status, changed) = await CallAsync(user, HttpMethod.Put, $"/api/v1/calendar/events/{id}", GuestBody(["carol@example.org", "dave@example.org"], notify: true, title: "Planning 2"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(3, changed.GetProperty("invitesSent").GetInt32());
        var mails = Enumerable.Range(0, outgoing.Sent.Count).Select(Wire).ToList();
        Assert.Equal(2, mails.Count(m => m.Contains("method=REQUEST", StringComparison.Ordinal)));
        var cancel = Assert.Single(mails, m => m.Contains("method=CANCEL", StringComparison.Ordinal));
        Assert.Contains("Subject: Canceled: Planning 2", cancel, StringComparison.Ordinal);
        Assert.Contains("bob@example.org", cancel, StringComparison.Ordinal);
        Assert.DoesNotContain("dave@example.org", cancel, StringComparison.Ordinal);
        Assert.Equal(["carol@example.org", "dave@example.org"], changed.GetProperty("guests").EnumerateArray().Select(g => g.GetProperty("address").GetString()));
    }

    [Fact]
    public async Task Only_The_Organizer_Can_Change_Who_Is_Invited()
    {
        var user = await SignInAsync();
        var text = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:theirs\r\nSUMMARY:Their meeting\r\nDTSTART:20261120T090000Z\r\nDTEND:20261120T100000Z\r\nORGANIZER:mailto:boss@example.org\r\nATTENDEE:mailto:alice@vinette.test\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        book.Items["theirs.ics"] = new StoredEvent("theirs.ics", "\"1\"", ICalCodec.Parse(text)!.Events[0], text);

        var (status, body) = await CallAsync(user, HttpMethod.Put, "/api/v1/calendar/events/theirs.ics", GuestBody(["x@example.org"], notify: true));
        var (_, read) = await CallAsync(user, HttpMethod.Get, "/api/v1/calendar/events/theirs.ics");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("calendar_not_organizer", body.GetProperty("code").GetString());
        Assert.False(read.GetProperty("canInvite").GetBoolean());
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task Deleting_An_Event_Can_Cancel_It_For_The_Guests()
    {
        var user = await SignInAsync();
        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["bob@example.org", "carol@example.org"], notify: false));
        var id = made.GetProperty("id").GetString()!;

        var (status, _) = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{id}?notify=true");

        Assert.Equal(HttpStatusCode.NoContent, status);
        Assert.Equal(2, outgoing.Sent.Count);
        Assert.All(Enumerable.Range(0, 2).Select(Wire), m => Assert.Contains("method=CANCEL", m, StringComparison.Ordinal));
        Assert.Empty(book.Items);
    }

    [Fact]
    public async Task Deleting_Without_The_Question_Answered_Yes_Mails_Nobody()
    {
        var user = await SignInAsync();
        var (_, made) = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["bob@example.org"], notify: false));

        _ = await CallAsync(user, HttpMethod.Delete, $"/api/v1/calendar/events/{made.GetProperty("id").GetString()}");

        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task The_Audit_Log_Counts_The_Invitations_But_Never_Names_Anyone()
    {
        var user = await SignInAsync();

        _ = await CallAsync(user, HttpMethod.Post, "/api/v1/calendar/events", GuestBody(["secret.person@example.org"], notify: true, title: "Secret therapy"));

        var invite = Assert.Single(audit.Events, e => e.Type == "calendar.invite");
        var text = System.Text.Json.JsonSerializer.Serialize(invite);
        Assert.Contains("request", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.org", text, StringComparison.Ordinal);
    }
}
