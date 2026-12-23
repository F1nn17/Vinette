using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>Body of the code step: the code of the authenticator app, or a recovery code.</summary>
public sealed record SecondFactorCodeBody
{
    [Required, StringLength(32)]
    public string Code { get; init; } = string.Empty;
}

/// <summary>Body of the passkey step: the ticket that came with the options, and what the authenticator answered (<c>credential.toJSON()</c> in the browser).</summary>
public sealed record PasskeyAnswerBody
{
    [Required, StringLength(8192)]
    public string Ticket { get; init; } = string.Empty;

    public JsonElement Response { get; init; }
}

/// <summary>Body of a change that asks for the password again.</summary>
public sealed record ConfirmPasswordBody
{
    [Required, StringLength(1024)]
    public string CurrentPassword { get; init; } = string.Empty;
}

public sealed record EnableAuthenticatorBody
{
    [Required, StringLength(8192)]
    public string Ticket { get; init; } = string.Empty;

    [Required, StringLength(32)]
    public string Code { get; init; } = string.Empty;
}

public sealed record AddPasskeyBody
{
    [Required, StringLength(8192)]
    public string Ticket { get; init; } = string.Empty;

    [Required, StringLength(TwoFactorRecord.MaxPasskeyNameLength, MinimumLength = 1)]
    public string Name { get; init; } = string.Empty;

    public JsonElement Response { get; init; }
}

/// <param name="Id">The credential id.</param>
public sealed record PasskeyInfo(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>What the settings show of the second factor.</summary>
/// <param name="AuthenticatorEnabled">An authenticator app is set up.</param>
/// <param name="Passkeys">The passkeys, oldest first.</param>
/// <param name="RecoveryCodesLeft">How many recovery codes can still be used.</param>
/// <param name="PasskeysAvailable">Whether this installation offers passkeys.</param>
public sealed record TwoFactorStatusResponse(bool AuthenticatorEnabled, IReadOnlyList<PasskeyInfo> Passkeys, int RecoveryCodesLeft, bool PasskeysAvailable);

/// <summary>The secret and address for an authenticator app, and the ticket to send back with the first code.</summary>
public sealed record AuthenticatorSetupResponse(string Secret, string Uri, string Ticket);

/// <summary>A factor was turned on; the recovery codes are shown only now (empty when there were codes already).</summary>
public sealed record FactorEnabledResponse(IReadOnlyList<string> RecoveryCodes, TwoFactorStatusResponse Status);

public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);

/// <summary>What the browser gives to <c>navigator.credentials</c> (the options of the library, as JSON), and the ticket that goes back with the answer.</summary>
public sealed record PasskeyOptionsResponse(JsonElement Options, string Ticket);

/// <summary>The second step of signing in, and the settings that turn it on (VIN-213, ADR-0025).</summary>
public static partial class TwoFactorEndpoints
{
    public static IEndpointRouteBuilder MapTwoFactor(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/auth/2fa").WithTags("Auth");

        // The sign-in that waits for its second step has a cookie but no session yet: these three read the cookie themselves.
        group.MapPost("/verify", VerifyCodeAsync)
            .AllowAnonymous()
            .RequireRateLimiting(LoginRateLimiting.PolicyName)
            .WithName("VerifySecondFactorCode")
            .Produces<LoginResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/passkey/options", PasskeySignInOptionsAsync)
            .AllowAnonymous()
            .RequireRateLimiting(LoginRateLimiting.PolicyName)
            .WithName("GetSecondFactorPasskeyOptions")
            .Produces<PasskeyOptionsResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/passkey/verify", VerifyPasskeyAsync)
            .AllowAnonymous()
            .RequireRateLimiting(LoginRateLimiting.PolicyName)
            .WithName("VerifySecondFactorPasskey")
            .Produces<LoginResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/", GetStatusAsync)
            .WithName("GetTwoFactor")
            .Produces<TwoFactorStatusResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/authenticator/begin", BeginAuthenticatorAsync)
            .WithName("BeginAuthenticatorSetup")
            .Produces<AuthenticatorSetupResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/authenticator", EnableAuthenticatorAsync)
            .WithName("EnableAuthenticator")
            .Produces<FactorEnabledResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/authenticator/remove", DisableAuthenticatorAsync)
            .WithName("DisableAuthenticator")
            .Produces<TwoFactorStatusResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/recovery-codes", RegenerateRecoveryCodesAsync)
            .WithName("RegenerateRecoveryCodes")
            .Produces<RecoveryCodesResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/passkeys/options", BeginPasskeyAsync)
            .WithName("BeginPasskeySetup")
            .Produces<PasskeyOptionsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapPost("/passkeys", AddPasskeyAsync)
            .WithName("AddPasskey")
            .Produces<FactorEnabledResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/passkeys/{id}/remove", RemovePasskeyAsync)
            .WithName("RemovePasskey")
            .Produces<TwoFactorStatusResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        return api;
    }

    // ---- The second step of signing in -------------------------------------------------------------------------------------------------------------

    private static Task<IResult> VerifyCodeAsync(SecondFactorCodeBody body, HttpContext http, SecondStep step, TwoFactorService twoFactor, CancellationToken cancellationToken) =>
        step.RunAsync(http, async (pending, token) =>
            await twoFactor.VerifyCodeAsync(pending.Address, body.Code, token) switch
            {
                SecondFactorKind.Authenticator => "authenticator",
                SecondFactorKind.RecoveryCode => "recovery",
                _ => null,
            }, cancellationToken);

    private static async Task<IResult> PasskeySignInOptionsAsync(HttpContext http, SessionService sessions, PasskeyService passkeys, CancellationToken cancellationToken)
    {
        var pending = await sessions.PeekPendingAsync(SessionCookie.Read(http.Request), cancellationToken);
        if (pending is null)
        {
            return Problem(StatusCodes.Status401Unauthorized, "Sign in required.", ErrorCodes.Unauthorized);
        }

        try
        {
            if (!passkeys.Available || await passkeys.BeginSignInAsync(pending.Address, pending.Id, http, cancellationToken) is not { } begun)
            {
                return Problem(StatusCodes.Status404NotFound, "There is no passkey to sign in with.", ErrorCodes.TwoFactorDisabled);
            }

            return Results.Ok(new PasskeyOptionsResponse(JsonSerializer.Deserialize<JsonElement>(begun.Options), begun.Ticket));
        }
        catch (TwoFactorUnavailableException)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "The sign-in cannot be completed now.", ErrorCodes.TwoFactorUnavailable);
        }
    }

    private static Task<IResult> VerifyPasskeyAsync(PasskeyAnswerBody body, HttpContext http, SecondStep step, PasskeyService passkeys, CancellationToken cancellationToken) =>
        step.RunAsync(http, async (pending, token) =>
            passkeys.Available && await passkeys.VerifySignInAsync(pending.Address, pending.Id, body.Ticket, body.Response, http, token) ? "passkey" : null, cancellationToken);

    // ---- Settings ----------------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> GetStatusAsync(HttpContext http, TwoFactorService twoFactor, PasskeyService passkeys, IOptions<AuthOptions> auth, CancellationToken cancellationToken)
    {
        if (Unavailable(http, twoFactor, auth) is { } refused)
        {
            return refused;
        }

        return await GuardAsync(async () => Results.Ok(Status(await twoFactor.GetAsync(http.GetSession()!.Address, cancellationToken), passkeys)));
    }

    private static async Task<IResult> BeginAuthenticatorAsync(ConfirmPasswordBody body, HttpContext http, SettingsGuard guard, TwoFactorService twoFactor, CancellationToken cancellationToken)
    {
        if (await guard.EnterAsync(http, body.CurrentPassword, "begin_authenticator", cancellationToken) is { } refused)
        {
            return refused;
        }

        return Results.Ok(AuthenticatorSetup(twoFactor.BeginTotp(http.GetSession()!.Address)));
    }

    private static async Task<IResult> EnableAuthenticatorAsync(EnableAuthenticatorBody body, HttpContext http, SettingsGuard guard, TwoFactorService twoFactor, PasskeyService passkeys, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (guard.Refuse(http) is { } refused)
        {
            return refused;
        }

        var address = http.GetSession()!.Address;
        return await GuardAsync(async () =>
        {
            if (await twoFactor.EnableTotpAsync(address, body.Ticket, body.Code, cancellationToken) is not { } enabled)
            {
                return Problem(StatusCodes.Status400BadRequest, "The code is not right. Check the app and try the new code.", ErrorCodes.SecondFactorInvalid);
            }

            guard.Record(http, "authenticator_enabled", address);
            return Results.Ok(new FactorEnabledResponse(enabled.RecoveryCodes, Status(enabled.Record, passkeys)));
        });
    }

    private static async Task<IResult> DisableAuthenticatorAsync(ConfirmPasswordBody body, HttpContext http, SettingsGuard guard, TwoFactorService twoFactor, PasskeyService passkeys, SecondFactorPolicy policy, CancellationToken cancellationToken)
    {
        if (await guard.EnterAsync(http, body.CurrentPassword, "disable_authenticator", cancellationToken) is { } refused)
        {
            return refused;
        }

        var address = http.GetSession()!.Address;
        return await GuardAsync(async () =>
        {
            if (policy.Enforced && !SecondFactorPolicy.KeepsAStepWithoutAuthenticator(await twoFactor.GetAsync(address, cancellationToken)))
            {
                return Problem(StatusCodes.Status409Conflict, "This installation requires a second step of signing in: add a passkey first, or keep the authenticator app.", ErrorCodes.SecondFactorRequired);
            }

            var record = await twoFactor.DisableTotpAsync(address, cancellationToken);
            guard.Record(http, "authenticator_disabled", address);
            return Results.Ok(Status(record, passkeys));
        });
    }

    private static async Task<IResult> RegenerateRecoveryCodesAsync(ConfirmPasswordBody body, HttpContext http, SettingsGuard guard, TwoFactorService twoFactor, CancellationToken cancellationToken)
    {
        if (await guard.EnterAsync(http, body.CurrentPassword, "regenerate_recovery_codes", cancellationToken) is { } refused)
        {
            return refused;
        }

        var address = http.GetSession()!.Address;
        return await GuardAsync(async () =>
        {
            if (await twoFactor.RegenerateRecoveryCodesAsync(address, cancellationToken) is not { } codes)
            {
                return Problem(StatusCodes.Status409Conflict, "Turn on a second factor first: recovery codes stand in for it.", ErrorCodes.TwoFactorConflict);
            }

            guard.Record(http, "recovery_codes_regenerated", address);
            return Results.Ok(new RecoveryCodesResponse(codes));
        });
    }

    private static async Task<IResult> BeginPasskeyAsync(ConfirmPasswordBody body, HttpContext http, SettingsGuard guard, PasskeyService passkeys, CancellationToken cancellationToken)
    {
        if (!passkeys.Available)
        {
            return Problem(StatusCodes.Status404NotFound, "Passkeys are not available here.", ErrorCodes.TwoFactorDisabled);
        }

        if (await guard.EnterAsync(http, body.CurrentPassword, "begin_passkey", cancellationToken) is { } refused)
        {
            return refused;
        }

        return await GuardAsync(async () =>
        {
            var begun = await passkeys.BeginRegistrationAsync(http.GetSession()!.Address, http, cancellationToken);
            return Results.Ok(new PasskeyOptionsResponse(JsonSerializer.Deserialize<JsonElement>(begun.Options), begun.Ticket));
        });
    }

    private static async Task<IResult> AddPasskeyAsync(AddPasskeyBody body, HttpContext http, SettingsGuard guard, PasskeyService passkeys, TwoFactorService twoFactor, CancellationToken cancellationToken)
    {
        if (guard.Refuse(http) is { } refused)
        {
            return refused;
        }

        var address = http.GetSession()!.Address;
        var name = body.Name.Trim();
        if (name.Length == 0 || name.Any(char.IsControl))
        {
            return Problem(StatusCodes.Status400BadRequest, "Give the passkey a name.", ErrorCodes.BadRequest);
        }

        return await GuardAsync(async () =>
        {
            if (await passkeys.CompleteRegistrationAsync(address, name, body.Ticket, body.Response, http, cancellationToken) is not { } added)
            {
                return Problem(StatusCodes.Status400BadRequest, "The passkey could not be added. Try again, or use another one.", ErrorCodes.SecondFactorInvalid);
            }

            guard.Record(http, "passkey_added", address);
            return Results.Ok(new FactorEnabledResponse(added.RecoveryCodes, Status(await twoFactor.GetAsync(address, cancellationToken), passkeys)));
        });
    }

    private static async Task<IResult> RemovePasskeyAsync(string id, ConfirmPasswordBody body, HttpContext http, SettingsGuard guard, PasskeyService passkeys, TwoFactorService twoFactor, SecondFactorPolicy policy, CancellationToken cancellationToken)
    {
        if (await guard.EnterAsync(http, body.CurrentPassword, "remove_passkey", cancellationToken) is { } refused)
        {
            return refused;
        }

        var address = http.GetSession()!.Address;
        return await GuardAsync(async () =>
        {
            if (policy.Enforced && !SecondFactorPolicy.KeepsAStepWithoutPasskey(await twoFactor.GetAsync(address, cancellationToken)))
            {
                return Problem(StatusCodes.Status409Conflict, "This installation requires a second step of signing in: set up the authenticator app before removing the last passkey.", ErrorCodes.SecondFactorRequired);
            }

            if (await passkeys.RemoveAsync(address, id, cancellationToken) is not { } record)
            {
                return Problem(StatusCodes.Status404NotFound, "There is no such passkey.", ErrorCodes.NotFound);
            }

            guard.Record(http, "passkey_removed", address);
            return Results.Ok(Status(record, passkeys));
        });
    }

    // ---- Helpers -----------------------------------------------------------------------------------------------------------------------------------

    private static TwoFactorStatusResponse Status(TwoFactorRecord record, PasskeyService passkeys) =>
        new(record.ProtectedTotpSecret is not null, [.. record.Passkeys.Select(p => new PasskeyInfo(p.Id, p.Name, p.CreatedAt, p.LastUsedAt))], TwoFactorService.RecoveryCodesLeft(record), passkeys.Available);

    private static AuthenticatorSetupResponse AuthenticatorSetup(TotpSetup setup) => new(setup.Secret, setup.Uri, setup.Ticket);

    /// <summary>The refusal when the second factor is not offered to this session; null when it is.</summary>
    internal static IResult? Unavailable(HttpContext http, TwoFactorService twoFactor, IOptions<AuthOptions> auth) =>
        auth.Value.Mode != AuthMode.Password || !twoFactor.Enabled || http.GetSession() is not { Kind: SessionSecretKind.Password }
            ? Problem(StatusCodes.Status404NotFound, "The second factor is not available here.", ErrorCodes.TwoFactorDisabled)
            : null;

    /// <summary>Turns an unreadable second-factor document into the answer 503 instead of an unhandled error.</summary>
    internal static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (TwoFactorUnavailableException)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "The second factor cannot be read or changed now.", ErrorCodes.TwoFactorUnavailable);
        }
    }

    internal static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}

/// <summary>
/// What every change of the second factor does first: the factor is offered here, and the password is shown again (a wrong one counts like a wrong password at
/// sign-in), so that a stolen open session cannot lock the owner out or add a key of its own.
/// </summary>
public sealed class SettingsGuard(TwoFactorService twoFactor, IOptions<AuthOptions> auth, SessionService sessions, ILoginAttempts attempts, IAuditLog audit)
{
    public IResult? Refuse(HttpContext http) => TwoFactorEndpoints.Unavailable(http, twoFactor, auth);

    /// <summary>Null when the change may go on; otherwise the answer to give.</summary>
    public async Task<IResult?> EnterAsync(HttpContext http, string password, string action, CancellationToken cancellationToken)
    {
        if (Refuse(http) is { } refused)
        {
            return refused;
        }

        return await ConfirmPasswordAsync(http, password, "auth.2fa", action, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks for the password again before a change that outlives the session (the second step, the forwarding of mail): a wrong one is counted by the same
    /// counters as a wrong password at sign-in, and a lock gives 429. Null when the change may go on; otherwise the answer to give.
    /// </summary>
    /// <param name="eventName">The audit event of a refusal.</param>
    public async Task<IResult?> ConfirmPasswordAsync(HttpContext http, string? password, string eventName, string action, CancellationToken cancellationToken)
    {
        var current = http.GetSession()!;
        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        if (await attempts.GetRetryAfterAsync(current.Address, clientIp, cancellationToken) is { } wait)
        {
            audit.Record(new AuditEvent(eventName, "throttled", current.Address, clientIp, new Dictionary<string, string> { ["action"] = action }));
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, wait, cancellationToken);
            return Results.Empty;
        }

        if (!sessions.HoldsPassword(current, password ?? string.Empty))
        {
            await attempts.RegisterFailureAsync(current.Address, clientIp, cancellationToken);
            audit.Record(new AuditEvent(eventName, "failed", current.Address, clientIp, new Dictionary<string, string> { ["action"] = action, ["reason"] = "wrong_password" }));
            return TwoFactorEndpoints.Problem(StatusCodes.Status400BadRequest, "The current password is incorrect.", ErrorCodes.WrongPassword);
        }

        return null;
    }

    /// <summary>Writes down a change that was made (what, never a code or a secret).</summary>
    public void Record(HttpContext http, string action, string address) =>
        audit.Record(new AuditEvent("auth.2fa", "succeeded", address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["action"] = action }));
}

/// <summary>
/// The second step of a sign-in that has passed the password: throttled and serialized like the password step (the same counters, so that a thief who knows
/// the password cannot guess codes without limit), and on success the mailbox is opened as after a password sign-in.
/// </summary>
public sealed partial class SecondStep(
    SessionService sessions,
    IMailGateway mail,
    ILoginAttempts attempts,
    Vinette.Api.Auth.TrustedDevices trusted,
    IMailboxGate gate,
    IOptions<AuthOptions> auth,
    IOptions<SessionLifetimeOptions> sessionOptions,
    TwoFactorService twoFactor,
    TimeProvider time,
    IAuditLog audit,
    ILoggerFactory loggerFactory)
{
    private static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(10);

    /// <param name="check">Looks at what the person gave; returns the name of the factor that passed, or null.</param>
    public async Task<IResult> RunAsync(HttpContext http, Func<Session, CancellationToken, Task<string?>> check, CancellationToken cancellationToken)
    {
        await http.RequestServices.GetRequiredService<SharedStateEpoch>().EnsureIntactAsync(cancellationToken); // VIN-313: a lost code list must not read as a wrong code, or as none

        var pending = await sessions.PeekPendingAsync(SessionCookie.Read(http.Request), cancellationToken);
        if (pending is null || auth.Value.Mode != AuthMode.Password || !twoFactor.Enabled)
        {
            return TwoFactorEndpoints.Problem(StatusCodes.Status401Unauthorized, "Sign in required.", ErrorCodes.Unauthorized);
        }

        var address = pending.Address;
        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var logger = loggerFactory.CreateLogger("Vinette.Api.Auth");
        async Task<IResult> ThrottledAsync(TimeSpan retryAfter)
        {
            audit.Record(new AuditEvent("auth.login", "throttled", address, clientIp));
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, retryAfter, cancellationToken);
            return Results.Empty;
        }

        var device = await trusted.RecogniseAsync(http, address, cancellationToken); // a trusted browser passes the lock of the whole mailbox here too (VIN-338)
        if (await attempts.GetRetryAfterAsync(address, clientIp, cancellationToken, device is not null) is { } wait)
        {
            return await ThrottledAsync(wait);
        }

        using var turnWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        turnWait.CancelAfter(TurnWait);
        ILockLease turn;
        try
        {
            turn = await gate.EnterAsync("login:" + address, turnWait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return await ThrottledAsync(TurnWait);
        }

        await using (turn)
        {
            device = await trusted.RecogniseAsync(http, address, cancellationToken);
            if (await attempts.GetRetryAfterAsync(address, clientIp, cancellationToken, device is not null) is { } waitNow)
            {
                return await ThrottledAsync(waitNow);
            }

            string? passed;
            try
            {
                passed = await check(pending, cancellationToken);
            }
            catch (TwoFactorUnavailableException)
            {
                audit.Record(new AuditEvent("auth.login", "unavailable", address, clientIp));
                return TwoFactorEndpoints.Problem(StatusCodes.Status503ServiceUnavailable, "The sign-in cannot be completed now.", ErrorCodes.TwoFactorUnavailable);
            }

            if (passed is null)
            {
                await attempts.RegisterFailureAsync(address, clientIp, cancellationToken);
                await trusted.RegisterFailureAsync(address, device, clientIp, cancellationToken);
                audit.Record(new AuditEvent("auth.login", "failed", address, clientIp, new Dictionary<string, string> { ["step"] = "second_factor" }));
                return TwoFactorEndpoints.Problem(StatusCodes.Status401Unauthorized, "That did not work. Check it and try again.", ErrorCodes.SecondFactorInvalid);
            }

            // One step at a time: the pending sign-in is consumed before the session is made, so the same answer cannot open two.
            if (await sessions.PeekPendingAsync(pending.Id, cancellationToken) is null)
            {
                return TwoFactorEndpoints.Problem(StatusCodes.Status401Unauthorized, "Sign in required.", ErrorCodes.Unauthorized);
            }

            var password = sessions.RevealPassword(pending);
            return await AuthEndpoints.FinishSignInAsync(http, address, password, pending.RememberMe, "password", sessions, mail, attempts, sessionOptions.Value, time, audit, logger, cancellationToken, secondFactor: passed);
        }
    }
}
