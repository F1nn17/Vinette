using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Dav;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;

namespace Vinette.Api.Calendar;

/// <summary>
/// The calendar on a CalDAV server (RFC 4791), as the signed-in mailbox (HTTP Basic with the login and the password of the session). Finds the calendar from
/// <see cref="CalendarOptions.Url"/> (principal, home set, first calendar that takes events; makes <c>calendar</c> if there is none), reads a range with the
/// server's own time filter and expands repeats itself, and writes events with their ETags. Nothing an event holds is logged. Every address the server hands
/// out must be on the host that was configured.
/// </summary>
public sealed class CalDavCalendarBook : ICalendarBook
{
    /// <summary>The name of the HTTP client (no redirects, no proxy).</summary>
    public const string ClientName = "caldav";

    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Cal = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace Apple = "http://apple.com/ns/ical/";

    /// <summary>One calendar of the user on the server.</summary>
    private sealed record CalendarRef(string Id, Uri Url, string Name, string Color);

    private readonly CalendarOptions settings;
    private readonly IMemoryCache cache;
    private readonly DavClient dav;

    public CalDavCalendarBook(IHttpClientFactory clients, IOptions<CalendarOptions> options, IMemoryCache cache, ILogger<CalDavCalendarBook> logger)
    {
        settings = options.Value;
        this.cache = cache;
        dav = new DavClient(clients, ClientName, settings.Enabled, settings.Timeout, logger, (message, inner) => new CalendarUnavailableException(message, inner));
    }

    public bool Enabled => settings.Enabled;

    public async Task<IReadOnlyList<CalendarInfo>> CalendarsAsync(MailCredentials credentials, CancellationToken cancellationToken) =>
        [.. (await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false)).Select(c => new CalendarInfo(c.Id, c.Name, c.Color))];

    public async Task<CalendarRange> RangeAsync(MailCredentials credentials, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, TimeZoneInfo zone, int max, IReadOnlyCollection<string>? calendars, CancellationToken cancellationToken)
    {
        var all = await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false);
        var chosen = calendars is null ? all : [.. all.Where(c => calendars.Contains(c.Id, StringComparer.Ordinal))];
        var entries = new List<CalendarEntry>();
        var read = 0;
        var cut = false;
        var budget = new ExpansionBudget(settings.MaxExpansionSteps);
        foreach (var calendar in chosen)
        {
            if (read > settings.MaxEvents)
            {
                cut = true;
                break;
            }

            (read, var stopped) = await ReadRangeAsync(credentials, calendar, rangeStart, rangeEnd, zone, max, entries, read, budget, cancellationToken).ConfigureAwait(false);
            cut |= stopped;
        }

        entries.Sort((a, b) => a.Occurrence.Start.CompareTo(b.Occurrence.Start));
        return new CalendarRange(entries.Count > max ? entries[..max] : entries, cut || budget.Exhausted);
    }

    /// <summary>Reads the times of one calendar into <paramref name="entries"/>; returns how many resources have been read in all and whether reading stopped at the limit of resources.</summary>
    private async Task<(int Read, bool Stopped)> ReadRangeAsync(MailCredentials credentials, CalendarRef calendarRef, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, TimeZoneInfo zone, int max, List<CalendarEntry> entries, int read, ExpansionBudget budget, CancellationToken cancellationToken)
    {
        var calendar = calendarRef.Url;
        var body = $"""<?xml version="1.0" encoding="utf-8"?><C:calendar-query xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:prop><D:getetag/><C:calendar-data/></D:prop><C:filter><C:comp-filter name="VCALENDAR"><C:comp-filter name="VEVENT"><C:time-range start="{Stamp(rangeStart)}" end="{Stamp(rangeEnd)}"/></C:comp-filter></C:comp-filter></C:filter></C:calendar-query>""";
        var answer = await dav.SendAsync(credentials, new HttpMethod("REPORT"), calendar, body, depth: "1", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.MultiStatus)
        {
            throw dav.Unavailable((int)answer.Status);
        }

        foreach (var response in dav.Responses(answer.Body))
        {
            if (response.Prop(Cal + "calendar-data") is not { Length: > 0 } text || DavClient.ResourceName(calendar, response.Href) is not { } id)
            {
                continue;
            }

            if (++read > settings.MaxEvents)
            {
                return (read, true);
            }

            if (ICalCodec.Parse(text, zone) is not { } file)
            {
                continue;
            }

            var etag = response.Prop(Dav + "getetag");
            entries.AddRange(ICalCodec.Expand(file.Events, rangeStart, rangeEnd, max, budget).Select(o => new CalendarEntry(IdOf(calendarRef, id), etag, o, calendarRef.Id)));
        }

        return (read, false);
    }

    public async Task<StoredEvent> GetAsync(MailCredentials credentials, string id, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var (text, etag) = await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        return Stored(id, etag, text, zone) ?? throw new CalendarEventNotFoundException();
    }

    public async Task<StoredEvent> CreateAsync(MailCredentials credentials, CalendarEventInput input, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var uid = Guid.NewGuid().ToString("D");
        var calendars = await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false);
        var target = input.Calendar is null ? calendars[0] : calendars.FirstOrDefault(c => c.Id == input.Calendar) ?? throw new CalendarNotFoundException();
        var id = IdOf(target, uid + ".ics");
        var text = ICalCodec.Write(uid, input, organizer: input.Attendees is { Count: > 0 } ? credentials.Address : null);
        var (status, etag) = await PutAsync(credentials, id, text, ifMatch: null, ifNoneMatch: "*", cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.PreconditionFailed)
        {
            throw new CalendarEventChangedException();
        }

        etag ??= (await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false)).ETag;
        return Stored(id, etag, text, zone) ?? throw dav.Unavailable(500);
    }

    public async Task<StoredEvent> UpdateAsync(MailCredentials credentials, string id, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var (existing, current) = await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        if (etag is not null && current is not null && etag != current)
        {
            throw new CalendarEventChangedException();
        }

        var uid = ICalCodec.Parse(existing, zone)?.Events.FirstOrDefault(e => e.RecurrenceId is null)?.Uid ?? id;
        var text = ICalCodec.Write(uid, input, existing, organizer: credentials.Address);
        var (status, written) = await PutAsync(credentials, id, text, ifMatch: current ?? etag, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.PreconditionFailed)
        {
            throw new CalendarEventChangedException();
        }

        if (status == HttpStatusCode.NotFound)
        {
            throw new CalendarEventNotFoundException();
        }

        written ??= (await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false)).ETag;
        return Stored(id, written, text, zone) ?? throw dav.Unavailable(500);
    }

    public async Task<StoredEvent> GetOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var (text, etag) = await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        var view = ICalCodec.OccurrenceView(text, occurrence, zone) ?? throw new CalendarOccurrenceNotFoundException();
        return new StoredEvent(id, etag, view, text);
    }

    public async Task<StoredEvent> UpdateOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, CalendarEventInput input, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        if (scope == OccurrenceScope.All)
        {
            return await UpdateAsync(credentials, id, input, etag, zone, cancellationToken).ConfigureAwait(false);
        }

        var (existing, current) = await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        if (etag is not null && current is not null && etag != current)
        {
            throw new CalendarEventChangedException();
        }

        if (scope == OccurrenceScope.This)
        {
            var text = ICalCodec.ChangeOccurrence(existing, occurrence, input, zone) ?? throw new CalendarOccurrenceNotFoundException();
            var (status, written) = await PutAsync(credentials, id, text, ifMatch: current ?? etag, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
            ThrowIfRefused(status);
            written ??= (await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false)).ETag;
            return new StoredEvent(id, written, ICalCodec.OccurrenceView(text, occurrence, zone) ?? throw dav.Unavailable(500), text);
        }

        // This and the following: a new event first (a name nobody has), then the old one is cut short; if the old one was changed meanwhile, the new one is taken back.
        var newUid = Guid.NewGuid().ToString("D");
        var split = ICalCodec.SplitFrom(existing, occurrence, input, newUid, zone) ?? throw new CalendarOccurrenceNotFoundException();
        var newId = IdOf((await LocateAsync(credentials, id, cancellationToken).ConfigureAwait(false)).Calendar, newUid + ".ics");
        var (madeStatus, madeTag) = await PutAsync(credentials, newId, split.NewText, ifMatch: null, ifNoneMatch: "*", cancellationToken).ConfigureAwait(false);
        ThrowIfRefused(madeStatus);
        var (cutStatus, _) = await PutAsync(credentials, id, split.OldText, ifMatch: current ?? etag, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
        if (cutStatus is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            await TryDeleteAsync(credentials, newId, cancellationToken).ConfigureAwait(false);
            ThrowIfRefused(cutStatus);
        }

        madeTag ??= (await ReadAsync(credentials, newId, cancellationToken).ConfigureAwait(false)).ETag;
        return Stored(newId, madeTag, split.NewText, zone) ?? throw dav.Unavailable(500);
    }

    public async Task DeleteOccurrenceAsync(MailCredentials credentials, string id, DateTimeOffset occurrence, OccurrenceScope scope, string? etag, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        if (scope == OccurrenceScope.All)
        {
            await DeleteAsync(credentials, id, etag, cancellationToken).ConfigureAwait(false);
            return;
        }

        var (existing, current) = await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        if (etag is not null && current is not null && etag != current)
        {
            throw new CalendarEventChangedException();
        }

        // From the first time on nothing would be left: the event itself goes.
        var master = ICalCodec.Parse(existing, zone)?.Events.FirstOrDefault(e => e.RecurrenceId is null);
        if (scope == OccurrenceScope.Following && master is not null && ICalCodec.OccurrenceView(existing, occurrence, zone) is not null && master.Start == occurrence)
        {
            await DeleteAsync(credentials, id, current ?? etag, cancellationToken).ConfigureAwait(false);
            return;
        }

        var text = (scope == OccurrenceScope.This ? ICalCodec.RemoveOccurrence(existing, occurrence, zone) : ICalCodec.EndSeriesBefore(existing, occurrence, zone)) ?? throw new CalendarOccurrenceNotFoundException();
        var (status, _) = await PutAsync(credentials, id, text, ifMatch: current ?? etag, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
        ThrowIfRefused(status);
    }

    private static void ThrowIfRefused(HttpStatusCode status)
    {
        if (status == HttpStatusCode.PreconditionFailed)
        {
            throw new CalendarEventChangedException();
        }

        if (status == HttpStatusCode.NotFound)
        {
            throw new CalendarEventNotFoundException();
        }
    }

    /// <summary>Takes back a resource that was made a moment ago; a failure is not worth reporting (the caller reports the one that matters).</summary>
    private async Task TryDeleteAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        try
        {
            _ = await dav.SendAsync(credentials, HttpMethod.Delete, await ResourceAsync(credentials, id, cancellationToken).ConfigureAwait(false), null, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CalendarUnavailableException)
        {
            // left behind: it is a copy of the series that the old event still holds
        }
    }

    public async Task DeleteAsync(MailCredentials credentials, string id, string? etag, CancellationToken cancellationToken)
    {
        var answer = await dav.SendAsync(credentials, HttpMethod.Delete, await ResourceAsync(credentials, id, cancellationToken).ConfigureAwait(false), null, ifMatch: etag, cancellationToken: cancellationToken).ConfigureAwait(false);
        switch (answer.Status)
        {
            case HttpStatusCode.NotFound:
                throw new CalendarEventNotFoundException();
            case HttpStatusCode.PreconditionFailed:
                throw new CalendarEventChangedException();
            default:
                if (!answer.Success)
                {
                    throw dav.Unavailable((int)answer.Status);
                }

                break;
        }
    }

    public async Task<InvitationSaved> SaveInvitationAsync(MailCredentials credentials, CalendarEvent invitation, string myAddress, string partStat, CancellationToken cancellationToken)
    {
        if (!Enabled || credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            return InvitationSaved.NoCalendar;
        }

        try
        {
            var text = ICalCodec.WriteInvited(invitation, myAddress, partStat);

            // A server keeps one resource per UID: if the meeting is in the calendar already (put there by another program, or by an earlier answer), that one is replaced.
            var name = (await NamesWithUidAsync(credentials, invitation.Uid, cancellationToken).ConfigureAwait(false)).FirstOrDefault()
                ?? IdOf((await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false))[0], InvitationName(invitation.Uid));
            var (status, _) = await PutAsync(credentials, name, text, ifMatch: null, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
            return status is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound ? InvitationSaved.Failed : InvitationSaved.Saved;
        }
        catch (CalendarUnavailableException)
        {
            return InvitationSaved.Failed;
        }
    }

    public async Task<bool> ApplyReplyAsync(MailCredentials credentials, string uid, string attendee, string partStat, CancellationToken cancellationToken)
    {
        if (!Enabled || credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            return false;
        }

        try
        {
            var changed = false;
            foreach (var id in await NamesWithUidAsync(credentials, uid, cancellationToken).ConfigureAwait(false))
            {
                var (text, etag) = await ReadAsync(credentials, id, cancellationToken).ConfigureAwait(false);
                if (ICalCodec.SetAttendeeAnswer(text, credentials.Address, attendee, partStat) is not { } updated)
                {
                    continue;
                }

                var (status, _) = await PutAsync(credentials, id, updated, ifMatch: etag, ifNoneMatch: null, cancellationToken).ConfigureAwait(false);
                changed |= status != HttpStatusCode.PreconditionFailed && status != HttpStatusCode.NotFound;
            }

            return changed;
        }
        catch (Exception exception) when (exception is CalendarUnavailableException or CalendarEventNotFoundException)
        {
            return false;
        }
    }

    public async Task<bool> RemoveByUidAsync(MailCredentials credentials, string uid, CancellationToken cancellationToken)
    {
        if (!Enabled || credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            return true;
        }

        try
        {
            var calendars = await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false);

            // The event may have been made by the same invitation (its name is known) or by another program (found by its UID), in any of the calendars.
            var names = new HashSet<string>(StringComparer.Ordinal) { IdOf(calendars[0], InvitationName(uid)) };
            names.UnionWith(await NamesWithUidAsync(credentials, uid, cancellationToken).ConfigureAwait(false));

            foreach (var name in names)
            {
                var answer = await dav.SendAsync(credentials, HttpMethod.Delete, await ResourceAsync(credentials, name, cancellationToken).ConfigureAwait(false), null, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!answer.Success && answer.Status != HttpStatusCode.NotFound)
                {
                    return false;
                }
            }

            return true;
        }
        catch (CalendarUnavailableException)
        {
            return false;
        }
    }

    /// <summary>The resources of the user's calendars whose event has this UID (the server searches by it), as ids.</summary>
    private async Task<List<string>> NamesWithUidAsync(MailCredentials credentials, string uid, CancellationToken cancellationToken)
    {
        var names = new List<string>();
        foreach (var calendar in await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false))
        {
            names.AddRange(await NamesWithUidInAsync(credentials, calendar, uid, cancellationToken).ConfigureAwait(false));
        }

        return names;
    }

    private async Task<List<string>> NamesWithUidInAsync(MailCredentials credentials, CalendarRef calendarRef, string uid, CancellationToken cancellationToken)
    {
        var calendar = calendarRef.Url;
        var body = $"""<?xml version="1.0" encoding="utf-8"?><C:calendar-query xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:prop><D:getetag/></D:prop><C:filter><C:comp-filter name="VCALENDAR"><C:comp-filter name="VEVENT"><C:prop-filter name="UID"><C:text-match collation="i;octet">{System.Security.SecurityElement.Escape(uid)}</C:text-match></C:prop-filter></C:comp-filter></C:comp-filter></C:filter></C:calendar-query>""";
        var found = await dav.SendAsync(credentials, new HttpMethod("REPORT"), calendar, body, depth: "1", cancellationToken: cancellationToken).ConfigureAwait(false);
        var names = new List<string>();
        if (found.Status == HttpStatusCode.MultiStatus)
        {
            foreach (var response in dav.Responses(found.Body))
            {
                if (DavClient.ResourceName(calendar, response.Href) is { } name)
                {
                    names.Add(IdOf(calendarRef, name));
                }
            }
        }

        return names;
    }

    /// <summary>The name an invitation is kept under: made from its UID, so that the same meeting always lands in the same place, whatever the UID holds.</summary>
    internal static string InvitationName(string uid) => "inv-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(uid))).Replace('+', '-').Replace('/', '_').TrimEnd('=')[..32] + ".ics";

    private static StoredEvent? Stored(string id, string? etag, string text, TimeZoneInfo zone) =>
        ICalCodec.Parse(text, zone) is { } file && file.Events.FirstOrDefault(e => e.RecurrenceId is null) is { } master ? new StoredEvent(id, etag, master, text) : null;

    private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static Uri Resource(Uri calendar, string name) => new(calendar, Uri.EscapeDataString(name));

    /// <summary>How an event is addressed in the API: its calendar's name, a colon, and the name of its resource (the name of a calendar is escaped, so it holds no colon).</summary>
    private static string IdOf(CalendarRef calendar, string name) => Uri.EscapeDataString(calendar.Id) + ":" + name;

    /// <summary>The calendar and the resource name an id stands for; an id without a calendar (from a time before there were several) is in the first one.</summary>
    private async Task<(CalendarRef Calendar, string Name)> LocateAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        var calendars = await CalendarListAsync(credentials, cancellationToken).ConfigureAwait(false);
        var colon = id.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            var named = Uri.UnescapeDataString(id[..colon]);
            if (calendars.FirstOrDefault(c => string.Equals(c.Id, named, StringComparison.Ordinal)) is { } found)
            {
                return (found, id[(colon + 1)..]);
            }
        }

        return (calendars[0], id);
    }

    private async Task<Uri> ResourceAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        var (calendar, name) = await LocateAsync(credentials, id, cancellationToken).ConfigureAwait(false);
        return Resource(calendar.Url, name);
    }

    private async Task<(string Text, string? ETag)> ReadAsync(MailCredentials credentials, string id, CancellationToken cancellationToken)
    {
        var answer = await dav.SendAsync(credentials, HttpMethod.Get, await ResourceAsync(credentials, id, cancellationToken).ConfigureAwait(false), null, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.Status == HttpStatusCode.NotFound)
        {
            throw new CalendarEventNotFoundException();
        }

        return answer.Success ? (answer.Body, answer.ETag) : throw dav.Unavailable((int)answer.Status);
    }

    private async Task<(HttpStatusCode Status, string? ETag)> PutAsync(MailCredentials credentials, string id, string text, string? ifMatch, string? ifNoneMatch, CancellationToken cancellationToken)
    {
        var answer = await dav.SendAsync(credentials, HttpMethod.Put, await ResourceAsync(credentials, id, cancellationToken).ConfigureAwait(false), text, contentType: "text/calendar; charset=utf-8", ifMatch: ifMatch, ifNoneMatch: ifNoneMatch, cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer.Status is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound || answer.Success
            ? (answer.Status, answer.ETag)
            : throw dav.Unavailable((int)answer.Status);
    }

    // ----- finding the calendar -----

    /// <summary>The most calendars of one user that are taken (a server with more is read as if it had these).</summary>
    private const int MaxCalendars = 30;

    private async Task<IReadOnlyList<CalendarRef>> CalendarListAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        if (!Enabled || credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            throw new CalendarUnavailableException("The calendar is not available in this sign-in mode.");
        }

        var key = "calendar:book:" + credentials.Address.ToLowerInvariant();
        if (cache.TryGetValue(key, out IReadOnlyList<CalendarRef>? known) && known is { Count: > 0 })
        {
            return known;
        }

        var found = await DiscoverAsync(credentials, cancellationToken).ConfigureAwait(false);
        _ = cache.Set(key, found, TimeSpan.FromMinutes(10));
        return found;
    }

    private static bool IsCalendar(DavResponse r) =>
        r.Element(Dav + "resourcetype")?.Element(Cal + "calendar") is not null
        && (r.Element(Cal + "supported-calendar-component-set") is not { } set || set.Elements(Cal + "comp").Any(c => string.Equals((string?)c.Attribute("name"), "VEVENT", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The name of a collection: the last segment of its address, unescaped.</summary>
    private static string CollectionId(Uri collection) =>
        Uri.UnescapeDataString(collection.AbsolutePath.TrimEnd('/').Split('/')[^1]);

    /// <summary>A colour as the server keeps it (<c>#RRGGBB</c> or <c>#RRGGBBAA</c>) cut to <c>#rrggbb</c>; empty if it is anything else.</summary>
    private static string ColorOf(string? text)
    {
        var color = (text ?? string.Empty).Trim();
        return color.Length is 7 or 9 && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit) ? color[..7].ToLowerInvariant() : string.Empty;
    }

    private static string NameOfCollection(DavResponse response, string id)
    {
        var name = (response.Prop(Dav + "displayname") ?? string.Empty).Trim();
        return name.Length == 0 || name.Length > 200 || name.Any(char.IsControl) ? id : name;
    }

    private async Task<IReadOnlyList<CalendarRef>> DiscoverAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        var root = RootFor(credentials.Address);
        const string first = """<?xml version="1.0" encoding="utf-8"?><D:propfind xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:prop><D:resourcetype/><C:supported-calendar-component-set/><D:current-user-principal/><C:calendar-home-set/></D:prop></D:propfind>""";
        var answer = await dav.SendAsync(credentials, new HttpMethod("PROPFIND"), root, first, depth: "0", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (answer.Status != HttpStatusCode.MultiStatus)
        {
            throw dav.Unavailable((int)answer.Status);
        }

        var self = dav.Responses(answer.Body).FirstOrDefault();
        if (self is not null && IsCalendar(self))
        {
            var rootId = CollectionId(root);
            return [new CalendarRef(rootId, root, rootId, string.Empty)];
        }

        var home = self?.HrefIn(Cal + "calendar-home-set");
        if (home is null && self?.HrefIn(Dav + "current-user-principal") is { } principal)
        {
            var second = await dav.SendAsync(credentials, new HttpMethod("PROPFIND"), dav.Resolve(root, principal), first, depth: "0", cancellationToken: cancellationToken).ConfigureAwait(false);
            home = second.Status == HttpStatusCode.MultiStatus ? dav.Responses(second.Body).FirstOrDefault()?.HrefIn(Cal + "calendar-home-set") : null;
        }

        var homeUri = DavClient.AsCollection(home is null ? root : dav.Resolve(root, home));
        const string list = """<?xml version="1.0" encoding="utf-8"?><D:propfind xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav" xmlns:A="http://apple.com/ns/ical/"><D:prop><D:resourcetype/><C:supported-calendar-component-set/><D:displayname/><A:calendar-color/></D:prop></D:propfind>""";
        var calendars = await dav.SendAsync(credentials, new HttpMethod("PROPFIND"), homeUri, list, depth: "1", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (calendars.Status != HttpStatusCode.MultiStatus)
        {
            throw dav.Unavailable((int)calendars.Status);
        }

        var found = new List<CalendarRef>();
        foreach (var calendar in dav.Responses(calendars.Body).Where(IsCalendar))
        {
            var url = DavClient.AsCollection(dav.Resolve(homeUri, calendar.Href));
            var id = CollectionId(url);
            if (id.Length > 0 && id.Length <= 200 && !id.Any(char.IsControl) && found.Count < MaxCalendars && !found.Any(c => c.Id == id))
            {
                found.Add(new CalendarRef(id, url, NameOfCollection(calendar, id), ColorOf(calendar.Prop(Apple + "calendar-color"))));
            }
        }

        if (found.Count > 0)
        {
            return found;
        }

        // A fresh account has no calendar: make the one every client expects.
        var made = new Uri(homeUri, "calendar/");
        const string make = """<?xml version="1.0" encoding="utf-8"?><D:mkcol xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><D:set><D:prop><D:resourcetype><D:collection/><C:calendar/></D:resourcetype><D:displayname>Calendar</D:displayname><C:supported-calendar-component-set><C:comp name="VEVENT"/></C:supported-calendar-component-set></D:prop></D:set></D:mkcol>""";
        var created = await dav.SendAsync(credentials, new HttpMethod("MKCOL"), made, make, cancellationToken: cancellationToken).ConfigureAwait(false);
        return created.Success || created.Status == HttpStatusCode.MethodNotAllowed ? [new CalendarRef(CollectionId(made), made, "Calendar", string.Empty)] : throw dav.Unavailable((int)created.Status);
    }

    private Uri RootFor(string address)
    {
        var text = (settings.Url ?? string.Empty).Replace("{user}", Uri.EscapeDataString(address), StringComparison.Ordinal);
        return DavClient.AsCollection(new Uri(text, UriKind.Absolute));
    }
}
