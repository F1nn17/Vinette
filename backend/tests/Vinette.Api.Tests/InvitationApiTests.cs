using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// Meetings in mail (VIN-224), through the real application against a real Dovecot: the card in the message, the answer to the organizer (and to nobody else),
/// the calendar, and the refusals. The sending of mail and the calendar server are replaced by recorders; no mail goes anywhere.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class InvitationApiTests(DovecotFixture dovecot) : IDisposable
{
    private readonly Outgoing outgoing = new();
    private readonly Calendar calendar = new();
    private readonly Recorder audit = new();

    private WebApplicationFactory<Program> Factory => field ??= new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
        b.UseSetting("SenderCheck:TrustedAuthservIds:0", "mail.vinette.test");
        b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOutgoingMail>();
            services.AddSingleton<IOutgoingMail>(outgoing);
            services.RemoveAll<ICalendarBook>();
            services.AddSingleton<ICalendarBook>(calendar);
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog>(audit);
        });
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Factory.Dispose();

    private sealed class Outgoing : IOutgoingMail
    {
        public List<ComposedMessage> Sent { get; } = [];

        /// <summary>Thrown instead of sending, to see what an answer that did not get out does.</summary>
        public Exception? Failure { get; set; }

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                return Task.FromException<SendOutcome>(Failure);
            }

            Sent.Add(message);
            return Task.FromResult(new SendOutcome(message, SentCopyOutcome.Saved, null));
        }
    }

    private sealed class Calendar : ICalendarBook
    {
        public bool Enabled { get; set; } = true;

        public InvitationSaved Outcome { get; set; } = InvitationSaved.Saved;

        public List<(string Uid, string PartStat, string Address)> Saved { get; } = [];

        public List<string> Removed { get; } = [];

        public Task<CalendarRange> RangeAsync(MailCredentials credentials, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, TimeZoneInfo zone, int max, IReadOnlyCollection<string>? calendars, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<CalendarInfo>> CalendarsAsync(MailCredentials credentials, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<StoredEvent> GetAsync(MailCredentials credentials, string id, TimeZoneInfo zone, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<StoredEvent> CreateAsync(MailCredentials credentials, CalendarEventInput input, TimeZoneInfo zone, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<StoredEvent> UpdateAsync(MailCredentials credentials, string id, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<StoredEvent> GetOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, TimeZoneInfo zone, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<StoredEvent> UpdateOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<InvitationSaved> SaveInvitationAsync(MailCredentials credentials, CalendarEvent invitation, string myAddress, string partStat, CancellationToken cancellationToken)
        {
            Saved.Add((invitation.Uid, partStat, myAddress));
            return Task.FromResult(Outcome);
        }

        public List<(string Uid, string Address, string PartStat)> Applied { get; } = [];

        public bool ApplyWorks { get; set; } = true;

        public Task<bool> ApplyReplyAsync(MailCredentials credentials, string uid, string attendee, string partStat, CancellationToken cancellationToken)
        {
            Applied.Add((uid, attendee, partStat));
            return Task.FromResult(ApplyWorks);
        }

        public Task<bool> RemoveByUidAsync(MailCredentials credentials, string uid, CancellationToken cancellationToken)
        {
            Removed.Add(uid);
            return Task.FromResult(Outcome != InvitationSaved.Failed);
        }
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

    /// <summary>A mailbox of its own with one fixture in it; the id of that message.</summary>
    private async Task<(HttpClient Client, string Session, string Id, string Address)> WithAsync(string fixture)
    {
        var account = await dovecot.CreateAccountAsync("inv" + Guid.NewGuid().ToString("N")[..10], Token);
        await dovecot.SaveFixtureAsync(account, "INBOX", fixture, Token);
        return await SignInToAsync(account);
    }

    /// <summary>The same with a message written out in the test, given the address of the new mailbox.</summary>
    private async Task<(HttpClient Client, string Session, string Id, string Address)> WithRawAsync(Func<string, string> message)
    {
        var account = await dovecot.CreateAccountAsync("inv" + Guid.NewGuid().ToString("N")[..10], Token);
        await dovecot.SaveRawMessageAsync(account, "INBOX", message(account.Address), Token);
        return await SignInToAsync(account);
    }

    private async Task<(HttpClient Client, string Session, string Id, string Address)> SignInToAsync(MailAccount account)
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var session = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=10&preview=false");
        request.Headers.Add("Cookie", session);
        var list = JsonElement.Parse(await (await client.SendAsync(request, Token)).Content.ReadAsStringAsync(Token));
        var id = list.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetString()!;
        return (client, session[(SessionCookie.Name.Length + 1)..], id, account.Address);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> AnswerAsync(HttpClient client, string session, string id, string response)
    {
        using var result = await CsrfClient.PostJsonAsync(client, $"/api/v1/messages/{id}/invitation", new { response }, Token, sessionId: session);
        var text = await result.Content.ReadAsStringAsync(Token);
        return (result.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string session, string id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/messages/{id}");
        request.Headers.Add("Cookie", SessionCookie.Name + "=" + session);
        using var response = await client.SendAsync(request, Token);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task An_Opened_Invitation_Shows_The_Card_And_A_Plain_Message_Shows_None()
    {
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        var message = await ReadAsync(client, session, id);

        var card = message.GetProperty("invitation");
        Assert.Equal("request", card.GetProperty("method").GetString());
        Assert.Equal("Planning", card.GetProperty("title").GetString());
        Assert.Equal("2026-10-20T08:00:00Z", card.GetProperty("start").GetString());
        Assert.True(card.GetProperty("canRespond").GetBoolean());
        Assert.True(card.GetProperty("canUseCalendar").GetBoolean());
        var (plainClient, plainSession, plainId, _) = await WithAsync("01-plain-ascii.eml");
        Assert.False((await ReadAsync(plainClient, plainSession, plainId)).TryGetProperty("invitation", out var none) && none.ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public async Task Accepting_Sends_The_Answer_To_The_Organizer_Alone_And_Puts_The_Meeting_In_The_Calendar()
    {
        var (client, session, id, me) = await WithAsync("invitations/request-weekly-berlin.eml");

        var (status, result) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("replySent").GetBoolean());
        Assert.Equal("saved", result.GetProperty("calendar").GetString());
        Assert.Equal("saved", result.GetProperty("copy").GetString());
        var sent = Assert.Single(outgoing.Sent);
        Assert.Equal(["olga@example.org"], sent.Envelope.Recipients);
        Assert.Equal(me, sent.Envelope.From);
        var mail = Encoding.UTF8.GetString(sent.Raw.Span);
        Assert.Contains("Subject: Accepted: Planning", mail, StringComparison.Ordinal);
        Assert.Contains("text/calendar", mail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("method=REPLY", mail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("METHOD:REPLY", mail, StringComparison.Ordinal);
        Assert.Contains("PARTSTAT=ACCEPTED", mail, StringComparison.Ordinal);
        Assert.Contains("UID:planning-weekly-1", mail, StringComparison.Ordinal);
        Assert.DoesNotContain("bob@vinette.test", mail, StringComparison.Ordinal); // the other attendees are not part of the answer
        Assert.Equal([("planning-weekly-1", "ACCEPTED", me)], calendar.Saved);
    }

    [Fact]
    public async Task Maybe_Answers_Tentatively_And_Declining_Answers_And_Takes_The_Meeting_Out()
    {
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        var (_, maybe) = await AnswerAsync(client, session, id, "tentative");
        var (_, no) = await AnswerAsync(client, session, id, "declined");

        Assert.Equal("saved", maybe.GetProperty("calendar").GetString());
        Assert.Equal("removed", no.GetProperty("calendar").GetString());
        Assert.Equal(2, outgoing.Sent.Count);
        Assert.Contains("PARTSTAT=TENTATIVE", Encoding.UTF8.GetString(outgoing.Sent[0].Raw.Span), StringComparison.Ordinal);
        Assert.Contains("PARTSTAT=DECLINED", Encoding.UTF8.GetString(outgoing.Sent[1].Raw.Span), StringComparison.Ordinal);
        Assert.Equal(["planning-weekly-1"], calendar.Removed);
    }

    [Fact]
    public async Task Without_A_Calendar_The_Answer_Is_Still_Sent()
    {
        calendar.Enabled = false;
        calendar.Outcome = InvitationSaved.NoCalendar;
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        var (status, result) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("replySent").GetBoolean());
        Assert.Equal("none", result.GetProperty("calendar").GetString());
        Assert.Empty(calendar.Saved);
        Assert.False((await ReadAsync(client, session, id)).GetProperty("invitation").GetProperty("canUseCalendar").GetBoolean());
    }

    [Fact]
    public async Task A_Calendar_That_Cannot_Be_Reached_Does_Not_Undo_The_Answer()
    {
        calendar.Outcome = InvitationSaved.Failed;
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        var (status, result) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("replySent").GetBoolean());
        Assert.Equal("failed", result.GetProperty("calendar").GetString());
        _ = Assert.Single(outgoing.Sent);
    }

    [Fact]
    public async Task The_Answer_Goes_To_The_Organizer_Not_To_The_Sender()
    {
        var (client, session, id, _) = await WithAsync("invitations/other-organizer.eml");

        var (status, _) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["olga@example.org"], Assert.Single(outgoing.Sent).Envelope.Recipients);
    }

    [Fact]
    public async Task A_Called_Off_Meeting_Is_Taken_Out_Of_The_Calendar_And_Cannot_Be_Answered()
    {
        var (client, session, id, _) = await WithAsync("invitations/cancel.eml");

        var (answer, _) = await AnswerAsync(client, session, id, "accepted");
        var (remove, result) = await AnswerAsync(client, session, id, "remove");

        Assert.Equal(HttpStatusCode.BadRequest, answer);
        Assert.Equal(HttpStatusCode.OK, remove);
        Assert.Equal("removed", result.GetProperty("calendar").GetString());
        Assert.False(result.GetProperty("replySent").GetBoolean());
        Assert.Empty(outgoing.Sent);
        Assert.Equal(["planning-weekly-1"], calendar.Removed);
    }

    [Fact]
    public async Task A_Shared_Event_Is_Added_Without_An_Answer_And_Cannot_Be_Answered()
    {
        var (client, session, id, me) = await WithAsync("invitations/publish-allday.eml");

        var (answer, _) = await AnswerAsync(client, session, id, "accepted");
        var (add, result) = await AnswerAsync(client, session, id, "add");

        Assert.Equal(HttpStatusCode.BadRequest, answer);
        Assert.Equal(HttpStatusCode.OK, add);
        Assert.Equal("saved", result.GetProperty("calendar").GetString());
        Assert.Empty(outgoing.Sent);
        Assert.Equal([("company-day-1", "NEEDS-ACTION", me)], calendar.Saved);
    }

    [Theory]
    [InlineData("invitations/suspicious-sender.eml")] // the checks of our server failed
    [InlineData("invitations/no-organizer.eml")] // nobody to answer to
    [InlineData("invitations/reply.eml")] // somebody else's answer
    [InlineData("01-plain-ascii.eml")] // no meeting at all
    public async Task What_Cannot_Be_Answered_Sends_Nothing(string fixture)
    {
        var (client, session, id, _) = await WithAsync(fixture);

        var (status, body) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(fixture == "01-plain-ascii.eml" ? "no_invitation" : "no_invitation", body.GetProperty("code").GetString());
        Assert.Empty(outgoing.Sent);
        Assert.Empty(calendar.Saved);
    }

    [Theory]
    [InlineData("")]
    [InlineData("maybe")]
    [InlineData("ACCEPTED")]
    public async Task An_Answer_Must_Be_One_Of_The_Known_Ones(string response)
    {
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        var (status, _) = await AnswerAsync(client, session, id, response);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task The_Hostile_Meeting_Is_Only_Text_And_The_Answer_Goes_Where_The_Message_Says_And_Nowhere_Else()
    {
        var (client, session, id, _) = await WithAsync("invitations/hostile.eml");

        var card = (await ReadAsync(client, session, id)).GetProperty("invitation");
        var (status, _) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal("<img src=x onerror=alert(1)>Meeting", card.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, status);
        var sent = Assert.Single(outgoing.Sent);
        Assert.Equal(["mallory@evil.example"], sent.Envelope.Recipients);
        var mail = Encoding.UTF8.GetString(sent.Raw.Span);
        Assert.DoesNotContain("payload.exe", mail, StringComparison.Ordinal); // what the event attached is not echoed
        Assert.DoesNotContain("VALARM", mail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Audit_Says_What_Was_Decided_Never_Who_Or_What_About()
    {
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        _ = await AnswerAsync(client, session, id, "accepted");

        var recorded = Assert.Single(audit.Events, e => e.Type == "message.invitation");
        Assert.Equal("succeeded", recorded.Outcome);
        Assert.Equal("accepted", recorded.Details!["response"]);
        Assert.Equal("true", recorded.Details["reply"]);
        Assert.Equal("saved", recorded.Details["calendar"]);
        Assert.All(recorded.Details.Values, v => Assert.DoesNotContain("olga", v, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Planning", JsonSerializer.Serialize(recorded), StringComparison.Ordinal);
    }

    private static string ReplyTo(string organizer, string from = "bob@vinette.test", string attendee = "bob@vinette.test", string partStat = "DECLINED") => $"""
        From: Bob <{from}>
        To: <{organizer}>
        Date: Sun, 18 Oct 2026 09:00:00 +0200
        Message-ID: <rep-{Guid.NewGuid():N}@vinette.test>
        MIME-Version: 1.0
        Subject: Declined: Planning
        Content-Type: text/calendar; charset=utf-8; method=REPLY

        BEGIN:VCALENDAR
        VERSION:2.0
        METHOD:REPLY
        BEGIN:VEVENT
        UID:planning-weekly-1
        SEQUENCE:0
        SUMMARY:Planning
        DTSTART:20261020T080000Z
        ORGANIZER:mailto:{organizer}
        ATTENDEE;CN=Bob;PARTSTAT={partStat}:mailto:{attendee}
        END:VEVENT
        END:VCALENDAR
        """.Replace("\n        ", "\n", StringComparison.Ordinal).TrimStart();

    [Fact]
    public async Task The_Answer_Of_A_Guest_Can_Be_Taken_Into_The_Meeting_The_Reader_Organizes()
    {
        var (client, session, id, me) = await WithRawAsync(address => ReplyTo(address));

        var card = (await ReadAsync(client, session, id)).GetProperty("invitation");
        var (status, result) = await AnswerAsync(client, session, id, "apply");

        Assert.True(card.GetProperty("canRespond").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("updated", result.GetProperty("calendar").GetString());
        Assert.False(result.GetProperty("replySent").GetBoolean());
        Assert.Equal([("planning-weekly-1", "bob@vinette.test", "DECLINED")], calendar.Applied);
        Assert.Empty(outgoing.Sent);
        Assert.NotEmpty(me);
    }

    [Fact]
    public async Task An_Answer_From_Someone_Who_Is_Not_The_Guest_It_Names_Is_Not_Taken_In()
    {
        var (client, session, id, _) = await WithRawAsync(address => ReplyTo(address, from: "mallory@example.org"));

        var card = (await ReadAsync(client, session, id)).GetProperty("invitation");
        var (status, _) = await AnswerAsync(client, session, id, "apply");

        Assert.False(card.GetProperty("canRespond").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(calendar.Applied);
    }

    [Fact]
    public async Task An_Answer_To_A_Meeting_Of_Somebody_Else_Is_Not_Taken_In()
    {
        var (client, session, id, _) = await WithAsync("invitations/reply.eml");

        var (status, _) = await AnswerAsync(client, session, id, "apply");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(calendar.Applied);
    }

    [Theory]
    [InlineData("invitations/request-weekly-berlin.eml", "add")]
    [InlineData("invitations/cancel.eml", "remove")]
    public async Task Without_A_Calendar_Nothing_Can_Be_Put_In_Or_Taken_Out(string fixture, string response)
    {
        calendar.Enabled = false;
        var (client, session, id, _) = await WithAsync(fixture);

        var (status, result) = await AnswerAsync(client, session, id, response);

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("calendar_disabled", result.GetProperty("code").GetString());
        Assert.DoesNotContain(audit.Events, a => a.Type == "message.invitation");
    }

    [Fact]
    public async Task Without_A_Calendar_An_Answer_Of_A_Guest_Cannot_Be_Taken_In()
    {
        calendar.Enabled = false;
        var (client, session, id, _) = await WithRawAsync(address => ReplyTo(address));

        var (status, result) = await AnswerAsync(client, session, id, "apply");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("calendar_disabled", result.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false, HttpStatusCode.UnprocessableEntity, "send_refused", 1)]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, "send_uncertain", 0)]
    public async Task An_Answer_That_Did_Not_Get_Out_Leaves_The_Calendar_Alone(bool uncertain, HttpStatusCode expected, string code, int recorded)
    {
        outgoing.Failure = uncertain
            ? new MailUnavailableException("broke", new IOException("broke"), messageMayHaveBeenSent: true)
            : new MailRejectedException(SendRejection.Other, "refused");
        var (client, session, id, _) = await WithAsync("invitations/request-weekly-berlin.eml");

        var (status, result) = await AnswerAsync(client, session, id, "accepted");

        Assert.Equal(expected, status);
        Assert.Equal(code, result.GetProperty("code").GetString());
        Assert.Empty(calendar.Saved);
        var events = audit.Events.Where(a => a.Type == "message.invitation").ToList();
        Assert.Equal(recorded, events.Count);
        Assert.All(events, a => Assert.Equal(("failed", "false", "none"), (a.Outcome, a.Details!["reply"], a.Details["calendar"])));
    }
}
