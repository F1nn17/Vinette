using System.Diagnostics.Metrics;

namespace Vinette.Api.Endpoints;

/// <summary>
/// Counters of the things an administrator wants to watch: refused logins, limited sends, the end of scheduled messages
/// (meter <see cref="MeterName"/>). Tags carry only fixed words, never an address, a session id or message data. The meter costs
/// nothing while no exporter listens, so the code that counts does not ask whether metrics are on.
/// </summary>
public static class AppMetrics
{
    public const string MeterName = "Vinette.App";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> LoginFailures = Meter.CreateCounter<long>("vinette.login.failures", "{failure}", "Wrong passwords at sign-in.");
    private static readonly Counter<long> LoginRefused = Meter.CreateCounter<long>("vinette.login.refused", "{attempt}", "Sign-in attempts turned away because the guesser is locked out for a while.");
    private static readonly Counter<long> SendLimited = Meter.CreateCounter<long>("vinette.send.limited", "{message}", "Messages refused because the mailbox reached its sending limit.");
    private static readonly Counter<long> Unavailable = Meter.CreateCounter<long>("vinette.shared_state.unavailable", "{failure}", "Calls that could not reach the shared state (Redis): the request or the round was refused instead of guessing.");
    private static readonly Counter<long> CasConflicts = Meter.CreateCounter<long>("vinette.shared_state.conflicts", "{conflict}", "Writes to a shared document that lost to another writer and were redone, by kind of document.");
    private static readonly Counter<long> Refused = Meter.CreateCounter<long>("vinette.requests.refused", "{request}", "Requests turned away by a limit, by fixed reason (token_rate_limited, transfer_busy, transfer_capacity).");
    private static readonly Counter<long> WebhookCalls = Meter.CreateCounter<long>("vinette.webhooks.deliveries", "{delivery}", "Webhook announcements dealt with, by outcome (delivered, retried, failed, expired).");
    private static readonly Counter<long> ScheduledEnded = Meter.CreateCounter<long>("vinette.scheduled.ended", "{message}", "Scheduled messages that ended: sent, or failed with a fixed reason.");

    // What the last round saw of the queues: one number for the whole instance, never a name or an address. The gauges read these when a scrape asks.
    private static long epochMismatch = -1;
    private static long secondStepDocuments = -1;
    private static long webhooksQueued;
    private static long webhooksOldestAgeMs;
    private static long scheduledDue;
    private static long scheduledOldestOverdueMs;
    private static long webhookQueuedRound;
    private static long webhookOldestRound;

    static AppMetrics()
    {
        // Nothing is reported until there is something to say: an installation without security state in Redis has no such series.
        _ = Meter.CreateObservableGauge("vinette.shared_state.epoch_mismatch", () => Reported(ref epochMismatch), description: "1 while the security state in Redis is lost or replaced and signing in is closed, 0 otherwise.");
        _ = Meter.CreateObservableGauge("vinette.two_factor.documents", () => Reported(ref secondStepDocuments), "{document}", "Mailboxes with a second-step document in Redis, as this instance last counted.");
        _ = Meter.CreateObservableGauge("vinette.webhooks.queued", () => Interlocked.Read(ref webhooksQueued), "{announcement}", "Webhook announcements that were due or waiting for a retry in the last round (this instance's view).");
        _ = Meter.CreateObservableGauge("vinette.webhooks.oldest.age", () => Interlocked.Read(ref webhooksOldestAgeMs) / 1000.0, "s", "Age of the oldest webhook announcement that was due in the last round.");
        _ = Meter.CreateObservableGauge("vinette.scheduled.due", () => Interlocked.Read(ref scheduledDue), "{message}", "Scheduled messages whose time had come at the last sweep.");
        _ = Meter.CreateObservableGauge("vinette.scheduled.oldest.overdue", () => Interlocked.Read(ref scheduledOldestOverdueMs) / 1000.0, "s", "How long the most overdue scheduled message had waited at the last sweep.");
    }

    private static readonly Counter<long> Unconfirmed = Meter.CreateCounter<long>("vinette.security_writes.unconfirmed", "{write}", "Writes that narrow access which no replica confirmed in time, by reason.");
    private static readonly Counter<long> JournalReplayed = Meter.CreateCounter<long>("vinette.security_journal.replayed", "{record}", "Records of the security journal that had been lost in Redis and were applied again, by operation.");
    private static readonly Counter<long> JournalErrors = Meter.CreateCounter<long>("vinette.security_journal.errors", "{failure}", "Records of the security journal that could not be written or replayed, by stage.");

    public static void SecurityWriteUnconfirmed(string reason) => Unconfirmed.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public static void SecurityJournalReplayed(string operation) => JournalReplayed.Add(1, new KeyValuePair<string, object?>("op", operation));

    public static void SecurityJournalError(string stage) => JournalErrors.Add(1, new KeyValuePair<string, object?>("stage", stage));

    /// <summary>Zeroes, so that the first failure is an increase an alert can see and not a series that appears from nothing.</summary>
    public static void SecurityJournalStarted()
    {
        foreach (var reason in (string[])["timeout", "primary_changed", "error"])
        {
            Unconfirmed.Add(0, new KeyValuePair<string, object?>("reason", reason));
        }

        JournalErrors.Add(0, new KeyValuePair<string, object?>("stage", "write"));
        JournalErrors.Add(0, new KeyValuePair<string, object?>("stage", "replay"));
    }

    public static void SharedStateEpoch(bool mismatch) => Interlocked.Exchange(ref epochMismatch, mismatch ? 1 : 0);

    public static void SecondStepDocuments(long count) => Interlocked.Exchange(ref secondStepDocuments, count);

    private static IEnumerable<Measurement<long>> Reported(ref long value)
    {
        var read = Interlocked.Read(ref value);
        return read < 0 ? [] : [new Measurement<long>(read)];
    }

    public static void SharedStateUnreachable() => Unavailable.Add(1);

    /// <param name="kind">The fixed name of the kind of document (tokens, second factor, scheduled mail…), never an id.</param>
    public static void SharedWriteConflict(string kind) => CasConflicts.Add(1, new KeyValuePair<string, object?>("kind", kind));

    /// <param name="reason">A fixed word: token_rate_limited, transfer_busy, transfer_capacity.</param>
    public static void RequestRefused(string reason) => Refused.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <param name="outcome">delivered, retried, failed (given up) or expired.</param>
    public static void WebhookAnnouncement(string outcome, long count = 1) => WebhookCalls.Add(count, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>A round of webhooks begins: what the instances' tokens report is summed until <see cref="WebhookRoundEnd"/>.</summary>
    public static void WebhookRoundBegin()
    {
        _ = Interlocked.Exchange(ref webhookQueuedRound, 0);
        _ = Interlocked.Exchange(ref webhookOldestRound, 0);
    }

    public static void WebhookSeen(int queued, TimeSpan oldest)
    {
        _ = Interlocked.Add(ref webhookQueuedRound, queued);
        long age = (long)oldest.TotalMilliseconds;
        long seen;
        while (age > (seen = Interlocked.Read(ref webhookOldestRound)) && Interlocked.CompareExchange(ref webhookOldestRound, age, seen) != seen)
        {
        }
    }

    public static void WebhookRoundEnd()
    {
        Interlocked.Exchange(ref webhooksQueued, Interlocked.Read(ref webhookQueuedRound));
        Interlocked.Exchange(ref webhooksOldestAgeMs, Interlocked.Read(ref webhookOldestRound));
    }

    public static void ScheduledSweep(int due, TimeSpan oldestOverdue)
    {
        Interlocked.Exchange(ref scheduledDue, due);
        Interlocked.Exchange(ref scheduledOldestOverdueMs, (long)Math.Max(0, oldestOverdue.TotalMilliseconds));
    }

    public static void LoginFailed() => LoginFailures.Add(1);

    public static void LoginTurnedAway() => LoginRefused.Add(1);

    public static void SendRefused() => SendLimited.Add(1);

    public static void ScheduledSent() => ScheduledEnded.Add(1, new KeyValuePair<string, object?>("outcome", "sent"));

    /// <param name="problem">One of the fixed problem codes of a scheduled message (never free text).</param>
    public static void ScheduledFailed(string problem) =>
        ScheduledEnded.Add(1, new KeyValuePair<string, object?>("outcome", "failed"), new KeyValuePair<string, object?>("problem", problem));
}
