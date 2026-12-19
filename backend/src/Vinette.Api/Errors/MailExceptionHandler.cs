using Microsoft.AspNetCore.Diagnostics;
using Vinette.Api.Auth;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Errors;

/// <summary>
/// Turns failures of the mail gateway into answers. A mail server that no longer accepts the stored password
/// (changed or revoked) ends the web session at once: it can never work again, and the stored password must not be tried
/// further. A server that cannot be reached is a temporary 503.
/// </summary>
public sealed partial class MailExceptionHandler(
    IServiceProvider services,
    IProblemDetailsService problemDetails,
    ILogger<MailExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        switch (exception)
        {
            case MailAccessRevokedException when Vinette.Api.Accounts.ActiveAccount.Of(httpContext) is { } active:
                // An extra account (VIN-247): its server no longer takes the saved password. Only that account goes; the person's own session is as it was.
                await DisconnectAccountAsync(httpContext, active, cancellationToken);
                return await WriteAsync(
                    httpContext,
                    StatusCodes.Status409Conflict,
                    "The mail service no longer accepts the saved password of this mailbox. Connect it again.",
                    ErrorCodes.AccountRejected);

            case MailAccessRevokedException:
                await EndSessionAsync(httpContext, cancellationToken);
                SessionCookie.Clear(httpContext.Response);
                LogRevoked(httpContext.User.Identity?.Name);
                return await WriteAsync(
                    httpContext,
                    StatusCodes.Status401Unauthorized,
                    "The mail server no longer accepts the saved password. Sign in again.",
                    ErrorCodes.SessionRevoked);

            case MailUnavailableException:
                LogUnavailable(httpContext.User.Identity?.Name, exception);
                return await WriteAsync(
                    httpContext,
                    StatusCodes.Status503ServiceUnavailable,
                    "The mail server is temporarily unavailable.",
                    ErrorCodes.MailUnavailable);

            case MailBusyException busy:
                LogBusy(httpContext.User.Identity?.Name);
                httpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(busy.RetryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return await WriteAsync(
                    httpContext,
                    StatusCodes.Status503ServiceUnavailable,
                    "Mail is busy right now. Try again in a moment.",
                    ErrorCodes.MailBusy);

            case MailFolderNotFoundException:
                // The folder name is the user's data: not in the answer, not in the log.
                return await WriteAsync(httpContext, StatusCodes.Status404NotFound, "There is no such folder.", ErrorCodes.NotFound);

            case MailFolderExistsException:
                return await WriteAsync(httpContext, StatusCodes.Status409Conflict, "A folder with this name exists already.", ErrorCodes.FolderExists);

            case MailMessageNotFoundException:
                return await WriteAsync(httpContext, StatusCodes.Status404NotFound, "There is no such message.", ErrorCodes.NotFound);

            case MailMessageTooLargeException:
                return await WriteAsync(
                    httpContext,
                    StatusCodes.Status413PayloadTooLarge,
                    "The message is too large to be shown.",
                    ErrorCodes.PayloadTooLarge);

            case UidValidityChangedException:
                // The folder name is the user's data: it stays out of the log and the answer.
                LogUidValidityChanged(httpContext.User.Identity?.Name);
                return await WriteAsync(
                    httpContext,
                    StatusCodes.Status409Conflict,
                    "The folder was recreated on the mail server; what was loaded from it is out of date.",
                    ErrorCodes.UidValidityChanged);

            default:
                return false;
        }
    }

    private async Task DisconnectAccountAsync(HttpContext httpContext, Vinette.Api.Accounts.ActiveAccount active, CancellationToken cancellationToken)
    {
        if (httpContext.GetSession() is not { } session)
        {
            return;
        }

        _ = await services.GetRequiredService<SessionService>().RemoveAccountAsync(session.Id, active.Account.Handle, cancellationToken);
        await services.GetRequiredService<IMailGateway>().ReleaseAsync(SessionService.AccountConnectionId(session.Id, active.Account.Handle), cancellationToken);
        LogAccountRevoked(active.Account.ServerId);
    }

    private async Task EndSessionAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        // Resolved only now: hosts without sessions (tests of the error pipeline) do not need them.
        var sessionId = SessionCookie.Read(httpContext.Request);
        if (sessionId is null)
        {
            return;
        }

        var sessions = services.GetRequiredService<SessionService>();
        var gateway = services.GetRequiredService<IMailGateway>();
        var ended = new List<string> { sessionId };

        // The server no longer takes this password. Every other session of the mailbox that keeps the same one (a copy of the cookie on another device,
        // another browser) is as dead: ended now, so that none of them is tried against the mail server again.
        if (await sessions.PeekAsync(sessionId, cancellationToken) is { } current)
        {
            string? password = null;
            try
            {
                password = sessions.RevealPassword(current);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // the keys changed: nothing to compare, only this session goes
            }

            if (password is not null)
            {
                ended.AddRange(await sessions.EndSessionsAsync(current.Address, s => sessions.HoldsPassword(s, password), cancellationToken));
            }
        }

        await sessions.EndAsync(sessionId, cancellationToken);
        foreach (var id in ended.Distinct(StringComparer.Ordinal))
        {
            await gateway.ReleaseAsync(id, cancellationToken);
        }
    }

    private async ValueTask<bool> WriteAsync(HttpContext httpContext, int status, string title, string code)
    {
        httpContext.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = { Status = status, Title = title, Extensions = { ["code"] = code } },
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The mail server rejected the saved password of {Address}: session ended")]
    private partial void LogRevoked(string? address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The mail server {ServerId} rejected the saved password of an extra account: the account was disconnected")]
    private partial void LogAccountRevoked(string serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No free mail connection for {Address}: answered 503 with Retry-After")]
    private partial void LogBusy(string? address);

    [LoggerMessage(Level = LogLevel.Information, Message = "A message id of {Address} refers to a folder that was recreated: answered 409")]
    private partial void LogUidValidityChanged(string? address);

    // The exception text names its type and the mail server's message, never the credentials.
    [LoggerMessage(Level = LogLevel.Warning, Message = "The mail server is unavailable for {Address}")]
    private partial void LogUnavailable(string? address, Exception exception);
}
