using Vinette.Api.Audit;
using Vinette.Api.SharedState;
using Vinette.Core.Calendar;
using Vinette.Core.Mail;

namespace Vinette.Api.Calendar;

/// <summary>What became of the invitations sent for a change of an event.</summary>
/// <param name="Sent">The messages that went out.</param>
/// <param name="Failed">The messages that did not (an address the mail server refused, a limit reached, a broken connection).</param>
internal readonly record struct NoticeOutcome(int Sent, int Failed);

/// <summary>
/// The mail an organizer sends to the people invited to an event (VIN-266): an invitation (<c>METHOD:REQUEST</c>, also for a change of the meeting) or a cancellation
/// (<c>METHOD:CANCEL</c>), RFC 5546. One mail for each person, in the user's name, from the user's mailbox: it counts against the sending limits and is kept in "Sent" like any mail.
/// The addresses of the guests are never logged or written to the audit trail; only how many messages went.
/// </summary>
internal static class CalendarNotices
{
    /// <summary>Whether the user may send for this event: it has no organizer (an event of their own) or they are the organizer.</summary>
    internal static bool Organizes(CalendarEvent e, string myAddress) =>
        e.Organizer is not { Address.Length: > 0 } organizer || organizer.Address.Equals(myAddress, StringComparison.OrdinalIgnoreCase);

    /// <summary>The people of <paramref name="before"/> who are not among <paramref name="after"/> (the ones to tell that the meeting is no more theirs).</summary>
    internal static IReadOnlyList<CalendarPerson> Removed(IEnumerable<CalendarPerson> before, IEnumerable<CalendarPerson> after)
    {
        var stay = new HashSet<string>(after.Select(a => a.Address), StringComparer.OrdinalIgnoreCase);
        return [.. before.Where(b => b.Address.Length > 0 && !stay.Contains(b.Address))];
    }

    internal static async Task<NoticeOutcome> SendAsync(
        CalendarEvent e,
        string method,
        IReadOnlyList<CalendarPerson> to,
        MailCredentials credentials,
        IMessageComposer composer,
        IOutgoingMail outgoing,
        ISendLimiter limiter,
        CancellationToken cancellationToken)
    {
        var recipients = to.Where(p => p.Address.Length > 0 && !p.Address.Equals(credentials.Address, StringComparison.OrdinalIgnoreCase)).DistinctBy(p => p.Address, StringComparer.OrdinalIgnoreCase).ToList();
        string? calendarText = method == "REQUEST" ? ICalCodec.WriteNotice(e, method, recipients) : null;
        var subject = (method == "CANCEL" ? "Canceled: " : e.Sequence > 0 ? "Updated invitation: " : "Invitation: ") + e.Summary;
        var text = method == "CANCEL"
            ? $"{credentials.Address} has canceled: {e.Summary}"
            : $"{credentials.Address} invites you to: {e.Summary}";
        var sent = 0;
        var failed = 0;
        foreach (var person in recipients)
        {
            // Each message counts against the limits; when they are reached, the rest is not sent.
            if (await limiter.TryAcquireAsync(credentials.Key, 1, cancellationToken).ConfigureAwait(false) is not null)
            {
                failed++;
                continue;
            }

            try
            {
                var calendar = calendarText ?? ICalCodec.WriteNotice(e, method, [person]);
                var mail = composer.ComposeInvitationReply(new InvitationReply(
                    new MailAddressInfo(string.Empty, credentials.Address),
                    new MailAddressInfo(person.Name, person.Address),
                    subject,
                    text,
                    calendar,
                    method));
                _ = await outgoing.SendComposedAsync(credentials, mail, cancellationToken).ConfigureAwait(false);
                sent++;
            }
            catch (Exception exception) when (exception is ArgumentException or MailRejectedException or MailUnavailableException)
            {
                failed++;
            }
        }

        return new NoticeOutcome(sent, failed);
    }

    internal static void Record(IAuditLog audit, MailCredentials credentials, string? ip, string method, NoticeOutcome outcome) =>
        audit.Record(new AuditEvent("calendar.invite", outcome.Failed == 0 ? "succeeded" : "failed", credentials.Address, ip, new Dictionary<string, string>
        {
            ["method"] = method.ToLowerInvariant(),
            ["sent"] = outcome.Sent.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["failed"] = outcome.Failed.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }));
}
