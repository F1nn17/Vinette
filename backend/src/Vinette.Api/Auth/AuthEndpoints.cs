using System.Security.Claims;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Api.Auth;

public static partial class AuthEndpoints
{
    private const int MaxUserAgentLength = 256;

    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder api)
    {
        api.MapGet("/me", (ClaimsPrincipal user) => new MeResponse(user.Identity!.Name!))
            .WithName("GetMe")
            .WithTags("Auth")
            .Produces<MeResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        var auth = api.MapGroup("/auth").WithTags("Auth");

        auth.MapPost("/login", LoginAsync)
            .AllowAnonymous()
            .RequireRateLimiting(LoginRateLimiting.PolicyName)
            .WithName("Login")
            .Produces<LoginResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/logout", LogoutAsync)
            .AllowAnonymous()
            .WithName("Logout")
            .Produces(StatusCodes.Status204NoContent);

        auth.MapPost("/logout-all", LogoutEverywhereAsync)
            .WithName("LogoutEverywhere")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        return api;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequestBody body,
        HttpContext http,
        IAuthenticator authenticator,
        ILoginAttempts attempts,
        SessionService sessions,
        IMailGateway mail,
        IOptions<SessionLifetimeOptions> sessionOptions,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Vinette.Api.Auth");
        var address = body.Address.Trim();
        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        var client = new ClientInfo(clientIp, userAgent.Length > MaxUserAgentLength ? userAgent[..MaxUserAgentLength] : userAgent);

        // Locked mailboxes and addresses are turned away without bothering the mail server, even for a correct password.
        if (await attempts.GetRetryAfterAsync(address, clientIp, cancellationToken) is { } wait)
        {
            LogLoginThrottled(logger, address, clientIp, (int)Math.Ceiling(wait.TotalSeconds));
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, wait, cancellationToken);
            return Results.Empty;
        }

        var result = await authenticator.AuthenticateAsync(new LoginRequest(address, body.Password), client, cancellationToken);

        switch (result.Outcome)
        {
            case AuthenticationOutcome.InvalidCredentials:
                await attempts.RegisterFailureAsync(address, clientIp, cancellationToken);
                LogLoginRejected(logger, address, clientIp);
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "The address or password is incorrect.",
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.InvalidCredentials });

            case AuthenticationOutcome.ServerUnavailable:
                LogMailServerUnavailable(logger, address, result.Diagnostic);
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "The mail server is temporarily unavailable.",
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.MailUnavailable });
        }

        // A new id on every login (no session fixation); a session the browser still holds is ended.
        var previous = SessionCookie.Read(http.Request);
        if (previous is not null)
        {
            await sessions.EndAsync(previous, cancellationToken);
        }

        await attempts.RegisterSuccessAsync(address, clientIp, cancellationToken);

        // The mail server has just accepted this password. Another session of the mailbox that holds a different one holds a password that is no longer
        // the mailbox's (it was changed): it is ended now, and its mail connection let go, instead of waiting for the server to refuse it one day.
        var outdated = await sessions.EndSessionsAsync(address, s => !sessions.HoldsPassword(s, body.Password), cancellationToken);
        foreach (var id in outdated)
        {
            await mail.ReleaseAsync(id, cancellationToken);
        }

        if (outdated.Count > 0)
        {
            LogOutdatedSessionsEnded(logger, address, outdated.Count);
        }

        var session = await sessions.CreateAsync(address, body.Password, body.RememberMe, clientIp, cancellationToken);
        SessionCookie.Write(http.Response, session.Id, body.RememberMe, sessionOptions.Value, time);
        LogLoginSucceeded(logger, address, clientIp, body.RememberMe);

        return Results.Ok(new LoginResponse(session.Address));
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, SessionService sessions, IMailGateway mail, CancellationToken cancellationToken)
    {
        var sessionId = SessionCookie.Read(http.Request);
        if (sessionId is not null)
        {
            await sessions.EndAsync(sessionId, cancellationToken);
            await mail.ReleaseAsync(sessionId, cancellationToken);
        }

        SessionCookie.Clear(http.Response);
        return Results.NoContent();
    }

    /// <summary>Signs the mailbox out on every device: all its sessions end and their mail connections are closed (for a lost device or a stolen cookie).</summary>
    private static async Task<IResult> LogoutEverywhereAsync(HttpContext http, SessionService sessions, IMailGateway mail, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var current = http.GetSession() ?? throw new InvalidOperationException("The route requires a session.");
        var logger = loggerFactory.CreateLogger("Vinette.Api.Auth");
        var ended = await sessions.EndSessionsAsync(current.Address, _ => true, cancellationToken);
        await sessions.EndAsync(current.Id, cancellationToken);
        foreach (var id in ended.Append(current.Id).Distinct(StringComparer.Ordinal))
        {
            await mail.ReleaseAsync(id, cancellationToken);
        }

        LogSignedOutEverywhere(logger, current.Address, ended.Count);
        SessionCookie.Clear(http.Response);
        return Results.NoContent();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} older session(s) of {Address} ended: the mailbox signed in again with another password")]
    private static partial void LogOutdatedSessionsEnded(ILogger logger, string address, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Address} signed out everywhere ({Count} sessions ended)")]
    private static partial void LogSignedOutEverywhere(ILogger logger, string address, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Login throttled for {Address} from {ClientIp}: retry in {RetryAfterSeconds} s")]
    private static partial void LogLoginThrottled(ILogger logger, string address, string? clientIp, int retryAfterSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Login rejected for {Address} from {ClientIp}")]
    private static partial void LogLoginRejected(ILogger logger, string address, string? clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "Login succeeded for {Address} from {ClientIp} (remember me: {RememberMe})")]
    private static partial void LogLoginSucceeded(ILogger logger, string address, string? clientIp, bool rememberMe);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail server unavailable during login of {Address}: {Diagnostic}")]
    private static partial void LogMailServerUnavailable(ILogger logger, string address, string? diagnostic);
}
