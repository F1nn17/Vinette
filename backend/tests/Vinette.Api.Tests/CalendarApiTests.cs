using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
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

        public Task<IReadOnlyList<CalendarEntry>> RangeAsync(MailCredentials credentials, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, TimeZoneInfo zone, int max, CancellationToken cancellationToken)
        {
            Check();
            LastZone = zone;
            var file = ICalCodec.Parse(
                "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:a\r\nSUMMARY:Dentist\r\nLOCATION:Main St\r\nDTSTART:20261120T090000Z\r\nDTEND:20261120T100000Z\r\nEND:VEVENT\r\n"
                + "BEGIN:VEVENT\r\nUID:b\r\nSUMMARY:Holiday\r\nSTATUS:TENTATIVE\r\nDTSTART;VALUE=DATE:20261121\r\nDTEND;VALUE=DATE:20261123\r\nEND:VEVENT\r\n"
                + "BEGIN:VEVENT\r\nUID:c\r\nSUMMARY:Standup\r\nDTSTART:20261120T080000Z\r\nDTEND:20261120T081500Z\r\nRRULE:FREQ=DAILY;COUNT=3\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")!;
            var entries = ICalCodec.Expand(file.Events, rangeStart, rangeEnd, max).Select(o => new CalendarEntry(o.Event.Uid + ".ics", "\"1\"", o)).ToList();
            return Task.FromResult<IReadOnlyList<CalendarEntry>>(entries);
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
            var made = Make(id, "\"1\"", input);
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

            var changed = Make(id, "\"2\"", input);
            Items[id] = changed;
            return Task.FromResult(changed);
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

        public Task<bool> RemoveByUidAsync(MailCredentials credentials, string uid, CancellationToken cancellationToken) => throw new NotSupportedException();

        private static StoredEvent Make(string id, string etag, CalendarEventInput input)
        {
            var text = ICalCodec.Write(id, input);
            return new StoredEvent(id, etag, ICalCodec.Parse(text)!.Events[0], text);
        }
    }

    private readonly FakeBook book = new();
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

    private static object Body(string title = "Dentist", string start = "2026-11-20T09:00:00Z", string end = "2026-11-20T10:00:00Z", bool allDay = false, string repeat = "none", string? etag = null, string? timeZone = null) => new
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
}
