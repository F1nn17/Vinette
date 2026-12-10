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
    private static readonly Counter<long> ScheduledEnded = Meter.CreateCounter<long>("vinette.scheduled.ended", "{message}", "Scheduled messages that ended: sent, or failed with a fixed reason.");

    public static void LoginFailed() => LoginFailures.Add(1);

    public static void LoginTurnedAway() => LoginRefused.Add(1);

    public static void SendRefused() => SendLimited.Add(1);

    public static void ScheduledSent() => ScheduledEnded.Add(1, new KeyValuePair<string, object?>("outcome", "sent"));

    /// <param name="problem">One of the fixed problem codes of a scheduled message (never free text).</param>
    public static void ScheduledFailed(string problem) =>
        ScheduledEnded.Add(1, new KeyValuePair<string, object?>("outcome", "failed"), new KeyValuePair<string, object?>("problem", problem));
}
