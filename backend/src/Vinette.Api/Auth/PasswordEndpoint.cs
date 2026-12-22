using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Auth;

public static partial class AuthEndpoints
{
    /// <summary>How long a change waits for the turn of its mailbox.</summary>
    private static readonly TimeSpan PasswordTurnWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Changes the password of the signed-in mailbox (VIN-208, ADR-0022). The old password is asked for again (a wrong one counts like a wrong password at
    /// sign-in, so a stolen open session cannot be used to guess), the change is made by the administrator's service, and then every session of the mailbox
    /// ends and a new one is made for this browser with the new password; what waited to be sent later goes back to the drafts (it holds the old password).
    /// </summary>
    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordBody body,
        HttpContext http,
        IPasswordChanger changer,
        IOptions<PasswordChangeOptions> options,
        IOptions<AuthOptions> auth,
        ILoginAttempts attempts,
        IMailboxGate gate,
        SessionService sessions,
        IMailGateway mail,
        Vinette.Api.Scheduling.ScheduledMailService scheduled,
        IOptions<SessionLifetimeOptions> sessionOptions,
        TimeProvider time,
        IAuditLog audit,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var current = http.GetSession() ?? throw new InvalidOperationException("The route requires a session.");
        if (auth.Value.Mode != AuthMode.Password || !changer.Enabled || current.Kind != SessionSecretKind.Password)
        {
            return Problem(StatusCodes.Status404NotFound, "Changing the password is not available here.", ErrorCodes.PasswordChangeDisabled);
        }

        var logger = loggerFactory.CreateLogger("Vinette.Api.Auth");
        var address = current.Address;
        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        if (await attempts.GetRetryAfterAsync(address, clientIp, cancellationToken) is { } wait)
        {
            audit.Record(new AuditEvent("auth.password_change", "throttled", address, clientIp));
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, wait, cancellationToken);
            return Results.Empty;
        }

        using var turnWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        turnWait.CancelAfter(PasswordTurnWait);
        ILockLease turn;
        try
        {
            turn = await gate.EnterAsync("password:" + address, turnWait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, PasswordTurnWait, cancellationToken);
            return Results.Empty;
        }

        await using (turn)
        {
            if (!sessions.HoldsPassword(current, body.CurrentPassword))
            {
                await attempts.RegisterFailureAsync(address, clientIp, cancellationToken);
                audit.Record(new AuditEvent("auth.password_change", "failed", address, clientIp, new Dictionary<string, string> { ["reason"] = "wrong_password" }));
                return Problem(StatusCodes.Status400BadRequest, "The current password is incorrect.", ErrorCodes.WrongPassword);
            }

            if (!NewPasswordAcceptable(body.NewPassword, body.CurrentPassword, options.Value.MinLength))
            {
                return Problem(StatusCodes.Status422UnprocessableEntity, "The new password is too short or the same as the old one.", ErrorCodes.PasswordTooWeak);
            }

            var outcome = await changer.ChangeAsync(address, body.CurrentPassword, body.NewPassword, cancellationToken);
            switch (outcome)
            {
                case PasswordChangeOutcome.WrongPassword:
                    // The service knows better than the session (the password was changed elsewhere): count it, and end nothing.
                    await attempts.RegisterFailureAsync(address, clientIp, cancellationToken);
                    audit.Record(new AuditEvent("auth.password_change", "failed", address, clientIp, new Dictionary<string, string> { ["reason"] = "wrong_password" }));
                    return Problem(StatusCodes.Status400BadRequest, "The current password is incorrect.", ErrorCodes.WrongPassword);
                case PasswordChangeOutcome.Refused:
                    audit.Record(new AuditEvent("auth.password_change", "refused", address, clientIp));
                    return Problem(StatusCodes.Status422UnprocessableEntity, "The new password was not accepted.", ErrorCodes.PasswordRefused);
                case PasswordChangeOutcome.Unavailable:
                    audit.Record(new AuditEvent("auth.password_change", "unavailable", address, clientIp));
                    return Problem(StatusCodes.Status503ServiceUnavailable, "The password could not be changed now; nothing was changed.", ErrorCodes.PasswordChangeUnavailable);
            }

            // Changed. What waits in the queue holds the old password: it goes back to the drafts (the new password opens the mailbox from now on).
            var returned = 0;
            try
            {
                returned = await scheduled.ReturnAllToDraftsAsync(sessions.ToMailCredentials(current) with { Password = body.NewPassword }, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogScheduledNotReturned(logger, address, exception.GetType().Name);
            }

            var ended = await sessions.EndSessionsAsync(address, _ => true, cancellationToken);
            foreach (var id in ended.Append(current.Id).Distinct(StringComparer.Ordinal))
            {
                await mail.ReleaseAsync(id, cancellationToken);
            }

            // Tokens for scripts (VIN-234) hold the old password. By default they end with the change (VIN-273: a token made by someone who knew the old password must not
            // outlive the change that shuts them out); when the user asked to keep them, they are given the new password so that the scripts go on working.
            var appTokens = http.RequestServices.GetRequiredService<Vinette.Api.Tokens.AppTokenService>();
            var tokensEnded = 0;
            if (body.KeepAppTokens)
            {
                await appTokens.RekeyAsync(address, body.NewPassword, cancellationToken);
            }
            else
            {
                var ids = await appTokens.RevokeAllAsync(address, cancellationToken);
                tokensEnded = ids.Count;
                var runner = http.RequestServices.GetRequiredService<Vinette.Api.Tokens.WebhookRunner>();
                foreach (var connection in ids)
                {
                    await mail.ReleaseAsync(connection, cancellationToken);
                    await runner.ForgetAsync(connection, cancellationToken);
                }
            }

            await sessions.EndAsync(current.Id, cancellationToken);
            var session = await sessions.CreateAsync(address, body.NewPassword, current.RememberMe, clientIp, cancellationToken, Vinette.Core.Sessions.SessionDevice.FromUserAgent(http.Request.Headers.UserAgent.ToString()));
            SessionCookie.Write(http.Response, session.Id, current.RememberMe, sessionOptions.Value, time);
            await attempts.RegisterSuccessAsync(address, clientIp, cancellationToken);

            // Every trusted browser stops being trusted (VIN-338); this one has just shown the password and is trusted anew.
            var trusted = http.RequestServices.GetRequiredService<TrustedDevices>();
            try
            {
                await trusted.RevokeAllAsync(address, cancellationToken);
                await trusted.RememberAsync(http, address, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SharedStateUnavailableException)
            {
                // The password is changed: that answer must not turn into a failure.
                LogTrustNotWithdrawn(logger, address, exception.GetType().Name);
            }

            LogPasswordChanged(logger, address, ended.Count);
            audit.Record(new AuditEvent("auth.password_change", "succeeded", address, clientIp, new Dictionary<string, string>
            {
                ["sessionsEnded"] = (ended.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["scheduledReturned"] = returned.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["tokensEnded"] = tokensEnded.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }));
            return Results.NoContent();
        }
    }

    /// <summary>Vinette's own floor for a new password: long enough, different from the old one, no control characters. The service may ask for more.</summary>
    internal static bool NewPasswordAcceptable(string password, string current, int minLength) =>
        password.Length >= minLength
        && !string.Equals(password, current, StringComparison.Ordinal)
        && !password.Any(char.IsControl);

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    [LoggerMessage(Level = LogLevel.Error, Message = "The trusted browsers of {Address} could not be withdrawn after the password change ({Reason}); use \"sign out everywhere\"")]
    private static partial void LogTrustNotWithdrawn(ILogger logger, string address, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Address} changed the password ({Count} other session(s) ended)")]
    private static partial void LogPasswordChanged(ILogger logger, string address, int count);
}
