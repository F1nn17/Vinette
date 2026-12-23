using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Oidc;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Api.TwoFactor;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Auth;

public static partial class AuthEndpoints
{
    private const int MaxUserAgentLength = 256;

    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder api)
    {
        api.MapGet("/me", async (ClaimsPrincipal user, IPasswordChanger passwords, IOptions<AuthOptions> authOptions, Vinette.Core.Contacts.IContactBook contacts, Vinette.Core.Calendar.ICalendarBook calendar, Vinette.Core.Filters.IMailFilters filters, TwoFactorService twoFactor, Vinette.Api.Configuration.AccountServerCatalog accounts, Vinette.Api.Tokens.AppTokenService appTokens, IOptions<Vinette.Api.Configuration.TransferOptions> transfer, SecondFactorPolicy secondFactorPolicy, CancellationToken cancellationToken) =>
            {
                var password = authOptions.Value.Mode == AuthMode.Password;
                var mustSetUp = false;
                try
                {
                    mustSetUp = await secondFactorPolicy.MustSetUpAsync(user.Identity!.Name!, cancellationToken);
                }
                catch (Vinette.Core.TwoFactor.TwoFactorUnavailableException)
                {
                    mustSetUp = true; // not "has one": the client shows the setup screen, and the server refuses everything else until the document can be read
                }

                return new MeResponse(user.Identity!.Name!, passwords.Enabled && password, contacts.Enabled && password, filters.Enabled && password, twoFactor.Enabled && password, calendar.Enabled && password, accounts.Enabled && password, appTokens.Enabled && password, transfer.Value.Enabled, secondFactorPolicy.Enforced, mustSetUp);
            })
            .WithName("GetMe")
            .WithTags("Auth")
            .Produces<MeResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        var auth = api.MapGroup("/auth").WithTags("Auth");

        auth.MapGet("/config", GetConfig)
            .AllowAnonymous()
            .WithName("GetAuthConfig")
            .Produces<AuthConfigResponse>();

        auth.MapGet("/oidc/start", StartOidcAsync)
            .AllowAnonymous()
            .RequireRateLimiting(LoginRateLimiting.PolicyName)
            .WithName("StartOidcLogin")
            .Produces(StatusCodes.Status302Found)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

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
            .Produces(StatusCodes.Status204NoContent)
            .Produces<LogoutResponse>();

        auth.MapPost("/password", ChangePasswordAsync)
            .WithName("ChangePassword")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        auth.MapPost("/logout-all", LogoutEverywhereAsync)
            .WithName("LogoutEverywhere")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        auth.MapPost("/other-sessions", OtherSessionsAsync)
            .WithName("OtherSessions")
            .Produces<OtherSessionsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        _ = auth.MapOwnSessions();

        return api;
    }

    private static AuthConfigResponse GetConfig(IOptions<AuthOptions> auth) =>
        auth.Value.Mode == AuthMode.Oidc
            ? new AuthConfigResponse("oidc", string.IsNullOrWhiteSpace(auth.Value.Oidc.DisplayName) ? null : auth.Value.Oidc.DisplayName.Trim())
            : new AuthConfigResponse("password", null);

    /// <summary>Sends the browser to the identity provider (SSO mode). A top-level navigation: the sign-in is not an API call, so there is no body and no CSRF token.</summary>
    private static IResult StartOidcAsync(IOptions<AuthOptions> auth) =>
        auth.Value.Mode == AuthMode.Oidc
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [OidcServices.Scheme])
            : Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Sign-in through the organization is not enabled.",
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.LoginMethodDisabled });

    /// <summary>How long an attempt waits for the turn of its mailbox before it is told to come back later.</summary>
    private static readonly TimeSpan LoginTurnWait = TimeSpan.FromSeconds(10);

    private static async Task<IResult> LoginAsync(
        LoginRequestBody body,
        HttpContext http,
        IAuthenticator authenticator,
        ILoginAttempts attempts,
        TrustedDevices trusted,
        IMailboxGate gate,
        SessionService sessions,
        IMailGateway mail,
        IOptions<SessionLifetimeOptions> sessionOptions,
        IOptions<AuthOptions> auth,
        Vinette.Api.TwoFactor.TwoFactorService twoFactor,
        Vinette.Api.TwoFactor.PasskeyService passkeys,
        TimeProvider time,
        IAuditLog audit,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (auth.Value.Mode != AuthMode.Password)
        {
            // Where people sign in through the organization there is no password to type: the mail server would be asked for a password it does not use.
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Signing in with a password is not enabled.",
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.LoginMethodDisabled });
        }

        // VIN-313: with the security state lost, "no second step" would be a lie. Refused before the password is looked at, so that the answer tells nothing about it.
        await http.RequestServices.GetRequiredService<SharedStateEpoch>().EnsureIntactAsync(cancellationToken);

        var logger = loggerFactory.CreateLogger("Vinette.Api.Auth");
        var address = Vinette.Core.Mail.MailboxKey.Of(body.Address); // the key every store of the mailbox uses (HAI-1154 S4)
        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        async Task<IResult> ThrottledAsync(TimeSpan retryAfter)
        {
            LogLoginThrottled(logger, address, clientIp, (int)Math.Ceiling(retryAfter.TotalSeconds));
            audit.Record(new AuditEvent("auth.login", "throttled", address, clientIp));
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, retryAfter, cancellationToken);
            return Results.Empty;
        }

        var client = new ClientInfo(clientIp, userAgent.Length > MaxUserAgentLength ? userAgent[..MaxUserAgentLength] : userAgent);

        // Locked mailboxes and addresses are turned away without bothering the mail server, even for a correct password. A trusted browser (one that has
        // signed in to this mailbox before) is let past the lock of the mailbox as a whole, which a crowd of strangers can trigger (HAI-1154 S3, VIN-338).
        var device = await trusted.RecogniseAsync(http, address, cancellationToken);
        if (await attempts.GetRetryAfterAsync(address, clientIp, cancellationToken, device is not null) is { } wait)
        {
            return await ThrottledAsync(wait);
        }

        // One attempt per mailbox at a time (HAI-1154 S2): the mail server takes seconds to refuse a wrong password, and a failure is only counted when it
        // has answered, so a hundred attempts that arrive together would all pass the check above before the first failure is on record. They queue
        // instead, and each one looks at the lock again when its turn comes, after the ones before it have been counted.
        AuthenticationResult result;
        using (var turnWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            turnWait.CancelAfter(LoginTurnWait);
            ILockLease turn;
            try
            {
                turn = await gate.EnterAsync("login:" + address, turnWait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return await ThrottledAsync(LoginTurnWait);
            }

            await using (turn)
            {
                device = await trusted.RecogniseAsync(http, address, cancellationToken); // the attempts before this one may have used the trust up
                if (await attempts.GetRetryAfterAsync(address, clientIp, cancellationToken, device is not null) is { } waitNow)
                {
                    return await ThrottledAsync(waitNow);
                }

                result = await authenticator.AuthenticateAsync(new LoginRequest(address, body.Password), client, cancellationToken);
                if (result.Outcome == AuthenticationOutcome.InvalidCredentials)
                {
                    await attempts.RegisterFailureAsync(address, clientIp, cancellationToken); // counted before the next attempt of this mailbox is looked at
                    await trusted.RegisterFailureAsync(address, device, clientIp, cancellationToken);
                }
            }
        }

        switch (result.Outcome)
        {
            case AuthenticationOutcome.InvalidCredentials:
                LogLoginRejected(logger, address, clientIp);
                audit.Record(new AuditEvent("auth.login", "failed", address, clientIp));
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "The address or password is incorrect.",
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.InvalidCredentials });

            case AuthenticationOutcome.ServerUnavailable:
                LogMailServerUnavailable(logger, address, result.Diagnostic);
                audit.Record(new AuditEvent("auth.login", "unavailable", address, clientIp));
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "The mail server is temporarily unavailable.",
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.MailUnavailable });
        }

        // The password is right. Where the mailbox has a second factor, nothing opens yet: the password waits, encrypted, in a sign-in that opens nothing
        // (VIN-213), and the failures counted so far are not wiped by this success (a thief who knows the password must not reset the count by it).
        if (auth.Value.Mode == AuthMode.Password && await RequiresSecondFactorAsync(twoFactor, address, logger, cancellationToken) is { } secondFactor)
        {
            if (secondFactor.Unavailable)
            {
                audit.Record(new AuditEvent("auth.login", "unavailable", address, clientIp));
                return Problem(StatusCodes.Status503ServiceUnavailable, "The sign-in cannot be completed now.", ErrorCodes.TwoFactorUnavailable);
            }

            if (SessionCookie.Read(http.Request) is { } stale)
            {
                await sessions.EndAsync(stale, cancellationToken);
                await mail.ReleaseAsync(stale, cancellationToken);
            }

            var pending = await sessions.CreatePendingAsync(address, body.Password, body.RememberMe, clientIp, cancellationToken);
            SessionCookie.Write(http.Response, pending.Id, rememberMe: false, sessionOptions.Value, time);
            audit.Record(new AuditEvent("auth.login", "second_factor_required", address, clientIp));
            return Results.Ok(new LoginResponse(address, SecondFactorRequired: true, SecondFactorMethods: secondFactor.Methods(passkeysAvailable: passkeys.Available)));
        }

        return await FinishSignInAsync(http, address, body.Password, body.RememberMe, "password", sessions, mail, attempts, sessionOptions.Value, time, audit, logger, cancellationToken);
    }

    /// <summary>
    /// The end of a sign-in, once everything it asks for has been shown (the password, and the second factor where there is one): a new id (no session fixation),
    /// the mailbox's counters start clean, the sessions that hold an outdated password end, the session and its cookie are made.
    /// </summary>
    internal static async Task<IResult> FinishSignInAsync(
        HttpContext http,
        string address,
        string password,
        bool rememberMe,
        string method,
        SessionService sessions,
        IMailGateway mail,
        ILoginAttempts attempts,
        SessionLifetimeOptions sessionOptions,
        TimeProvider time,
        IAuditLog audit,
        ILogger logger,
        CancellationToken cancellationToken,
        string? secondFactor = null)
    {
        var clientIp = http.Connection.RemoteIpAddress?.ToString();

        // Again, after the second step was read: data that was gone at that read took the marker with it (VIN-313).
        await http.RequestServices.GetRequiredService<SharedStateEpoch>().EnsureIntactAsync(cancellationToken);

        // A new id on every login (no session fixation); a session the browser still holds is ended.
        var previous = SessionCookie.Read(http.Request);
        if (previous is not null)
        {
            await sessions.EndAsync(previous, cancellationToken);
            await mail.ReleaseAsync(previous, cancellationToken); // its mail connection goes with it, not after the idle time
        }

        await attempts.RegisterSuccessAsync(address, clientIp, cancellationToken);

        // The mail server has just accepted this password. Another session of the mailbox that holds a different one holds a password that is no longer
        // the mailbox's (it was changed): it is ended now, and its mail connection let go, instead of waiting for the server to refuse it one day.
        var outdated = await sessions.EndSessionsAsync(address, s => s.Kind != SessionSecretKind.PasswordAwaitingSecondFactor && !sessions.HoldsPassword(s, password), cancellationToken);
        foreach (var id in outdated)
        {
            await mail.ReleaseAsync(id, cancellationToken);
        }

        var trusted = http.RequestServices.GetRequiredService<TrustedDevices>();
        if (outdated.Count > 0)
        {
            LogOutdatedSessionsEnded(logger, address, outdated.Count);
            await trusted.RevokeAllAsync(address, cancellationToken); // the password was changed elsewhere (VIN-338)
        }

        // The same for tokens for scripts (VIN-234): one that holds a password the mailbox no longer has is of no use and is ended with its connection.
        var appTokens = http.RequestServices.GetRequiredService<Vinette.Api.Tokens.AppTokenService>();
        foreach (var connection in await appTokens.RevokeNotHoldingAsync(address, password, cancellationToken))
        {
            await mail.ReleaseAsync(connection, cancellationToken);
        }

        var session = await sessions.CreateAsync(address, password, rememberMe, clientIp, cancellationToken, SessionDevice.FromUserAgent(http.Request.Headers.UserAgent.ToString()));
        SessionCookie.Write(http.Response, session.Id, rememberMe, sessionOptions, time);
        await trusted.RememberAsync(http, address, cancellationToken);
        _ = await SessionLimit.EnforceAsync(http, session, cancellationToken);
        LogLoginSucceeded(logger, address, clientIp, rememberMe);
        var details = new Dictionary<string, string> { ["method"] = method, ["rememberMe"] = rememberMe ? "true" : "false" };
        if (secondFactor is not null)
        {
            details["secondFactor"] = secondFactor;
        }

        audit.Record(new AuditEvent("auth.login", "succeeded", address, clientIp, details));

        return Results.Ok(new LoginResponse(session.Address));
    }

    private static async Task<SecondFactorNeed?> RequiresSecondFactorAsync(TwoFactorService twoFactor, string address, ILogger logger, CancellationToken cancellationToken)
    {
        if (!twoFactor.Enabled)
        {
            return null;
        }

        try
        {
            var record = await twoFactor.GetAsync(address, cancellationToken);
            return record.HasSecondFactor ? new SecondFactorNeed(false, record.ProtectedTotpSecret is not null, record.Passkeys.Count > 0) : null;
        }
        catch (Vinette.Core.TwoFactor.TwoFactorUnavailableException)
        {
            // Not "no second factor": a document that cannot be read must not open the mailbox with the password alone.
            LogTwoFactorUnreadable(logger, address);
            return new SecondFactorNeed(true, false, false);
        }
    }

    private sealed record SecondFactorNeed(bool Unavailable, bool Authenticator, bool Passkey)
    {
        public List<string> Methods(bool passkeysAvailable)
        {
            var methods = new List<string>(3);
            if (Authenticator)
            {
                methods.Add("authenticator");
            }

            if (Passkey && passkeysAvailable)
            {
                methods.Add("passkey");
            }

            methods.Add("recovery");
            return methods;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The second-factor document of {Address} cannot be read: signing in is refused until it can")]
    private static partial void LogTwoFactorUnreadable(ILogger logger, string address);

    private static async Task<IResult> LogoutAsync(HttpContext http, SessionService sessions, IMailGateway mail, IOptions<AuthOptions> auth, IAuditLog audit, CancellationToken cancellationToken)
    {
        var sessionId = SessionCookie.Read(http.Request);
        string? providerLogout = null;
        if (sessionId is not null)
        {
            var known = await sessions.PeekAsync(sessionId, cancellationToken);
            if (known is not null)
            {
                audit.Record(new AuditEvent("auth.logout", "succeeded", known.Address, http.Connection.RemoteIpAddress?.ToString()));
            }

            if (auth.Value.Mode == AuthMode.Oidc && known is { } session)
            {
                if (auth.Value.Oidc.EndProviderSession)
                {
                    providerLogout = await OidcLogout.BuildUrlAsync(http, sessions, session, cancellationToken);
                }

                if (OidcLogout.ChainOf(sessions, session) is { } chain)
                {
                    await OidcLogout.ReleaseChainsAsync(http, session.Address, [chain], cancellationToken);
                }
            }

            await sessions.EndAsync(sessionId, cancellationToken);
            await mail.ReleaseAsync(sessionId, cancellationToken);
        }

        SessionCookie.Clear(http.Response);
        return providerLogout is null ? Results.NoContent() : Results.Ok(new LogoutResponse(providerLogout));
    }

    /// <summary>Signs the mailbox out on every device: all its sessions end and their mail connections are closed (for a lost device or a stolen cookie).</summary>
    private static async Task<IResult> LogoutEverywhereAsync(HttpContext http, SessionService sessions, TrustedDevices trusted, IMailGateway mail, Vinette.Api.Scheduling.ScheduledMailService scheduled, IAuditLog audit, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var current = http.GetSession() ?? throw new InvalidOperationException("The route requires a session.");
        var logger = loggerFactory.CreateLogger("Vinette.Api.Auth");
        var chains = new List<string>();

        // First, so that a store that cannot be reached fails the whole call while there is still a session to try again with (VIN-338).
        await trusted.RevokeAllAsync(current.Address, cancellationToken);

        // What waits in the queue to be sent later would go out in the name of a mailbox whose owner has just said that a device is not theirs: it goes back
        // among the drafts first (this session still has the password to put it there), so nothing is sent and nothing is lost.
        var returned = 0;
        try
        {
            returned = await scheduled.ReturnAllToDraftsAsync(http.GetMailCredentials(sessions), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogScheduledNotReturned(logger, current.Address, exception.GetType().Name);
        }

        if (OidcLogout.ChainOf(sessions, current) is { } own)
        {
            chains.Add(own);
        }

        var ended = await sessions.EndSessionsAsync(
            current.Address,
            s =>
            {
                if (OidcLogout.ChainOf(sessions, s) is { } chain)
                {
                    chains.Add(chain);
                }

                return true;
            },
            cancellationToken);
        await OidcLogout.ReleaseChainsAsync(http, current.Address, chains, cancellationToken);
        await sessions.EndAsync(current.Id, cancellationToken);
        foreach (var id in ended.Append(current.Id).Distinct(StringComparer.Ordinal))
        {
            await mail.ReleaseAsync(id, cancellationToken);
        }

        LogSignedOutEverywhere(logger, current.Address, ended.Count);
        audit.Record(new AuditEvent("auth.logout_all", "succeeded", current.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["sessionsEnded"] = (ended.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), ["scheduledReturned"] = returned.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
        SessionCookie.Clear(http.Response);
        TrustedDevices.Forget(http.Response);
        return Results.NoContent();
    }

    /// <summary>What was changed in the second step of sign-in, as the client says it; the audit record carries one of these words and nothing else.</summary>
    private static readonly HashSet<string> OtherSessionsReasons = new(["authenticatorOn", "authenticatorOff", "passkeyAdded", "passkeyRemoved", "recoveryCodes"], StringComparer.Ordinal);

    /// <summary>
    /// After a change of the second step of sign-in the person is asked whether the other devices stay signed in (ASVS 5.0 7.4.3, VIN-312): <c>end: true</c>
    /// ends every other session of the mailbox and lets its mail connections go, <c>end: false</c> leaves them; the choice is recorded either way.
    /// The current session stays.
    /// </summary>
    private static async Task<IResult> OtherSessionsAsync(OtherSessionsRequest request, HttpContext http, SessionService sessions, IMailGateway mail, IAuditLog audit, CancellationToken cancellationToken)
    {
        var current = http.GetSession() ?? throw new InvalidOperationException("The route requires a session.");
        if (!OtherSessionsReasons.Contains(request.After ?? string.Empty))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The reason is not one of the known ones.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        var chains = new List<string>();
        var ended = new List<string>();
        if (request.End)
        {
            ended.AddRange(await sessions.EndSessionsAsync(
                current.Address,
                s =>
                {
                    if (s.Id == current.Id)
                    {
                        return false;
                    }

                    if (OidcLogout.ChainOf(sessions, s) is { } chain)
                    {
                        chains.Add(chain);
                    }

                    return true;
                },
                cancellationToken));
            await OidcLogout.ReleaseChainsAsync(http, current.Address, chains, cancellationToken);
            foreach (var id in ended)
            {
                await mail.ReleaseAsync(id, cancellationToken);
            }
        }

        audit.Record(new AuditEvent("auth.other_sessions", request.End ? "ended" : "kept", current.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["after"] = request.After!, ["sessionsEnded"] = ended.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
        return Results.Ok(new OtherSessionsResponse(ended.Count));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} older session(s) of {Address} ended: the mailbox signed in again with another password")]
    private static partial void LogOutdatedSessionsEnded(ILogger logger, string address, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled messages of {Address} could not be returned to the drafts at sign-out everywhere ({Reason})")]
    private static partial void LogScheduledNotReturned(ILogger logger, string address, string reason);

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
