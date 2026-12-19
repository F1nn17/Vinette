using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Api.Settings;
using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Mail;

/// <summary>Messages to postpone: they go to the folder "Snoozed" and come back to the inbox, unread, at <paramref name="Until"/>.</summary>
/// <param name="Ids">One to <see cref="MessageBatch.MaxMessages"/> identifiers of messages of one folder.</param>
/// <param name="Until">When they come back: in the future, within a year.</param>
public sealed record SnoozeRequest(IReadOnlyList<string>? Ids, DateTimeOffset? Until);

/// <summary>How many messages were postponed.</summary>
public sealed record SnoozeResult(int Snoozed);

/// <summary>An answer to a sent message is awaited: <paramref name="Days"/> from now, 1 to 30.</summary>
public sealed record RemindRequest(int? Days);

/// <summary>When the reminder is due.</summary>
public sealed record RemindResult(DateTimeOffset At);

/// <summary>What bringing back the postponed mail did.</summary>
public sealed record WakeResultDto(int Woken, int Reminded);

/// <summary>
/// Postponing mail and reminders (VIN-221). What is postponed lives on the mail server (a folder and the keyword <c>$VinetteWake</c>); the time it comes back is kept in the user's settings document under the Message-ID of
/// the message (VNT-22: a keyword for each time would fill the keyword vocabulary, which some servers limit), so it works from any instance and survives restarts. No password is kept. Bringing back is done when the client asks (<c>POST /snooze/wake</c>, which the screen does on opening and now and then).
/// </summary>
public static class SnoozeEndpoints
{
    public static IEndpointRouteBuilder MapSnooze(this IEndpointRouteBuilder api)
    {
        api.MapPost("/messages/snooze", SnoozeAsync)
            .WithName("SnoozeMessages")
            .WithTags("Mail")
            .Produces<SnoozeResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPost("/messages/{id}/remind", RemindAsync)
            .WithName("RemindIfNoAnswer")
            .WithTags("Mail")
            .Produces<RemindResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPost("/snooze/wake", WakeAsync)
            .WithName("WakeSnoozedMessages")
            .WithTags("Mail")
            .Produces<WakeResultDto>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    public const int MaxReminderDays = 30;

    private static async Task<IResult> SnoozeAsync(SnoozeRequest? request, HttpContext http, IMailGateway gateway, SessionService sessions, IUserSettingsStore settings, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (request?.Ids is not { Count: > 0 } raw || request.Until is not { } until || until <= now || until - now > SnoozeNames.MaxAhead)
        {
            return Problem(StatusCodes.Status400BadRequest, "Name the messages (ids) and a time in the future, within a year (until).", ErrorCodes.BadRequest);
        }

        var ids = new List<MessageId>(raw.Count);
        foreach (var text in raw)
        {
            if (!MessageId.TryParse(text, out var id))
            {
                return Problem(StatusCodes.Status400BadRequest, "A message identifier is not valid.", ErrorCodes.BadRequest);
            }

            ids.Add(id);
        }

        if (!MessageBatch.IsValid(ids, out var problem))
        {
            return Problem(StatusCodes.Status400BadRequest, problem!, ErrorCodes.BadRequest);
        }

        if (string.Equals(ids[0].Folder, SnoozeNames.Folder, StringComparison.OrdinalIgnoreCase))
        {
            return Problem(StatusCodes.Status409Conflict, "These messages are already postponed.", ErrorCodes.Conflict);
        }

        var credentials = http.GetMailCredentials(sessions);
        var schedule = new SettingsSnoozeSchedule(settings, credentials.Address);
        try
        {
            var done = await gateway.ExecuteAsync(credentials, (session, token) => session.SnoozeMessagesAsync(ids, until, schedule, token), cancellationToken);
            return Results.Ok(new SnoozeResult(done.Count));
        }
        catch (TooManySnoozesException)
        {
            return Problem(StatusCodes.Status409Conflict, "Too many messages are postponed or awaited. Wait until some come back.", ErrorCodes.TooManySnoozed);
        }
        catch (SnoozeScheduleTooLargeException)
        {
            return Problem(StatusCodes.Status409Conflict, "The settings are full, so one more time cannot be kept. Delete unused signatures or templates.", ErrorCodes.SettingsTooLarge);
        }
    }

    private static async Task<IResult> RemindAsync(MessageId id, RemindRequest? request, HttpContext http, IMailGateway gateway, SessionService sessions, IUserSettingsStore settings, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (request?.Days is not { } days || days is < 1 or > MaxReminderDays)
        {
            return Problem(StatusCodes.Status400BadRequest, $"Say in how many days (days), 1 to {MaxReminderDays}.", ErrorCodes.BadRequest);
        }

        var at = clock.GetUtcNow().AddDays(days);
        var credentials = http.GetMailCredentials(sessions);
        var schedule = new SettingsSnoozeSchedule(settings, credentials.Address);
        bool outcome;
        try
        {
            outcome = await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token));
                if (!folders.Any(f => f.Role == FolderRole.Sent && string.Equals(f.Path, id.Folder, StringComparison.Ordinal)))
                {
                    return false;
                }

                await session.SetReminderAsync(id, at, schedule, token);
                return true;
            },
            cancellationToken);
        }
        catch (TooManySnoozesException)
        {
            return Problem(StatusCodes.Status409Conflict, "Too many messages are postponed or awaited. Wait until some come back.", ErrorCodes.TooManySnoozed);
        }
        catch (SnoozeScheduleTooLargeException)
        {
            return Problem(StatusCodes.Status409Conflict, "The settings are full, so one more time cannot be kept. Delete unused signatures or templates.", ErrorCodes.SettingsTooLarge);
        }

        return outcome
            ? Results.Ok(new RemindResult(at))
            : Problem(StatusCodes.Status409Conflict, "A reminder can be set on a sent message only.", ErrorCodes.NotInSent);
    }

    private static async Task<IResult> WakeAsync(HttpContext http, IMailGateway gateway, SessionService sessions, IUserSettingsStore settings, TimeProvider clock, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        var schedule = new SettingsSnoozeSchedule(settings, credentials.Address);
        var result = await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token));
                var sent = folders.FirstOrDefault(f => f.Role == FolderRole.Sent && f.CanContainMessages)?.Path;
                return await session.WakeDueAsync(credentials.Address, sent, clock.GetUtcNow(), schedule, token);
            },
            cancellationToken);
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new WakeResultDto(result.Woken, result.Reminded));
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
