using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Api.TwoFactor;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Mail;

namespace Vinette.Api.Accounts;

/// <summary>One server of the administrator's list, as a user sees it: a name to pick, no host.</summary>
public sealed record AccountServerDto(string Id, string Name);

/// <summary>An extra mailbox connected in the session.</summary>
public sealed record AccountDto(string Handle, string ServerId, string ServerName, string Address, DateTimeOffset ConnectedAt);

/// <summary>What the "add mailbox" dialog and the account menu need.</summary>
public sealed record AccountsResponse(bool Enabled, int Max, IReadOnlyList<AccountServerDto> Servers, IReadOnlyList<AccountDto> Accounts);

/// <summary>Body of <c>POST /api/v1/accounts</c>: the server is picked by id; the user never names a host.</summary>
public sealed record ConnectAccountBody
{
    [Required, StringLength(40)]
    public string ServerId { get; init; } = string.Empty;

    [Required, StringLength(254)]
    public string Login { get; init; } = string.Empty;

    [Required, StringLength(1024)]
    public string Password { get; init; } = string.Empty;
}

/// <summary>
/// Extra mailboxes of a session (VIN-247, ADR-0028): list, connect, disconnect. The password goes to the server picked from the administrator's list and nowhere
/// else; it is kept in the session, encrypted, until the session ends or the account is disconnected.
/// </summary>
public static class AccountEndpoints
{
    private static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(10);

    public static IEndpointRouteBuilder MapAccounts(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/accounts").WithTags("Accounts");
        group.MapGet("/", ListAsync).WithName("ListAccounts").Produces<AccountsResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/", ConnectAsync).WithName("ConnectAccount").Produces<AccountDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status429TooManyRequests).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapDelete("/{handle}", DisconnectAsync).WithName("DisconnectAccount").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    private static bool Available(HttpContext http, AccountServerCatalog catalog, IOptions<AuthOptions> auth) =>
        catalog.Enabled && auth.Value.Mode == AuthMode.Password && http.GetSession() is { Kind: SessionSecretKind.Password };

    private static IResult Disabled() =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Several mailboxes are not enabled.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.AccountsDisabled });

    private static AccountDto ToDto(SessionAccount account, AccountServerCatalog catalog) =>
        new(account.Handle, account.ServerId, catalog.Offered.FirstOrDefault(s => s.Id == account.ServerId).Name ?? account.ServerId, account.Login, account.ConnectedAt);

    private static IResult ListAsync(HttpContext http, AccountServerCatalog catalog, IOptions<AuthOptions> auth, IOptions<AccountsOptions> options)
    {
        if (!Available(http, catalog, auth))
        {
            return Disabled();
        }

        var accounts = http.GetSession()!.Accounts ?? [];
        return Results.Ok(new AccountsResponse(
            true,
            options.Value.MaxPerUser,
            [.. catalog.Offered.Select(s => new AccountServerDto(s.Id, s.Name))],
            [.. accounts.Where(a => catalog.Find(a.ServerId) is not null).OrderBy(a => a.ConnectedAt).Select(a => ToDto(a, catalog))]));
    }

    private static async Task<IResult> ConnectAsync(
        ConnectAccountBody body,
        HttpContext http,
        AccountServerCatalog catalog,
        IOptions<AuthOptions> auth,
        IOptions<AccountsOptions> options,
        SessionService sessions,
        IMailSessionFactory factory,
        ShortConnectionGate checkGate,
        ILoginAttempts attempts,
        IMailboxGate gate,
        IAuditLog audit,
        IOptions<ImapOptions> primary,
        TwoFactorService twoFactor,
        CancellationToken cancellationToken)
    {
        if (!Available(http, catalog, auth))
        {
            return Disabled();
        }

        var session = http.GetSession()!;
        var clientIp = http.Connection.RemoteIpAddress?.ToString();
        var login = body.Login.Trim();
        if (catalog.Find(body.ServerId) is not { } server || login.Length == 0 || login.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            // A server that is not on the list is as good as one that does not exist: nothing is connected to, and nothing about the list is told.
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Check the mail service and the address.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        var max = options.Value.MaxPerUser;
        // A mailbox on the main server (Accounts:AllowPrimaryServer, VIN-274) is guessed at with the same password as its sign-in: the failures go to the lock of
        // the sign-in (the key of the login alone), not to a lock of their own, and a mailbox with the second step on is not connected this way at all.
        var onPrimary = AccountsPrimaryServerValidator.IsPrimary(server, primary.Value.Host);
        var key = onPrimary ? MailboxKey.Of(login) : MailboxKey.Of(login) + MailCredentials.KeySeparator + server.Id;
        if ((session.Accounts ?? []).Count >= max)
        {
            return TooMany();
        }

        if ((session.Accounts ?? []).Any(a => a.ServerId == server.Id && MailboxKey.Same(a.Login, login)))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "This mailbox is already connected.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.Conflict });
        }

        var secondStep = onPrimary && await twoFactor.IsRequiredAsync(MailboxKey.Of(login), cancellationToken);
        if (onPrimary)
        {
            // VIN-313: connecting a mailbox of the main server is a sign-in by password; a second step that was lost must not let it through.
            await http.RequestServices.GetRequiredService<Vinette.Api.SharedState.SharedStateEpoch>().EnsureIntactAsync(cancellationToken);
        }

        if (secondStep)
        {
            audit.Record(new AuditEvent("account.connect", "refused", session.Address, clientIp, Details(server.Id, login)));
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "This mailbox asks for a second step to sign in.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.AccountTwoFactor });
        }

        async Task<IResult> ThrottledAsync(TimeSpan retryAfter)
        {
            audit.Record(new AuditEvent("account.connect", "throttled", session.Address, clientIp, Details(server.Id, login)));
            await LoginRateLimiting.WriteTooManyRequestsAsync(http, retryAfter, cancellationToken);
            return Results.Empty;
        }

        // The same locks as the sign-in (VIN-157 and later): a wrong password against a foreign server counts per login and per client address, so Vinette
        // cannot be used to guess the passwords of mailboxes elsewhere.
        if (await attempts.GetRetryAfterAsync(key, clientIp, cancellationToken) is { } wait)
        {
            return await ThrottledAsync(wait);
        }

        var route = ActiveAccount.RouteOf(server);
        var probe = new MailCredentials("probe:" + Guid.NewGuid().ToString("N"), login, body.Password, clientIp, Route: route);
        using (var turnWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            turnWait.CancelAfter(TurnWait);
            ILockLease turn;
            try
            {
                turn = await gate.EnterAsync("account:" + key, turnWait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return await ThrottledAsync(TurnWait);
            }

            await using (turn)
            {
                if (await attempts.GetRetryAfterAsync(key, clientIp, cancellationToken) is { } waitNow)
                {
                    return await ThrottledAsync(waitNow);
                }

                try
                {
                    // Only the servers of the list are ever reached: the route comes from the configuration, not from the request.
                    // A place for the connection, as for a sign-in (VIN-292): a crowd of mailboxes connected at once must not open that many connections.
                    using var place = await checkGate.EnterAsync(cancellationToken);
                    await using var opened = await factory.OpenAsync(probe, cancellationToken);
                }
                catch (MailAccessRevokedException)
                {
                    await attempts.RegisterFailureAsync(key, clientIp, cancellationToken);
                    audit.Record(new AuditEvent("account.connect", "failed", session.Address, clientIp, Details(server.Id, login)));
                    return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "The address or password is incorrect.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.AccountRejected });
                }
                catch (MailUnavailableException)
                {
                    audit.Record(new AuditEvent("account.connect", "unavailable", session.Address, clientIp, Details(server.Id, login)));
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The mail service is temporarily unavailable.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.MailUnavailable });
                }

                await attempts.RegisterSuccessAsync(key, clientIp, cancellationToken);
            }
        }

        var (result, account) = await sessions.AddAccountAsync(session, server.Id, login, body.Password, max, cancellationToken);
        switch (result)
        {
            case AddAccountResult.TooMany:
                return TooMany();
            case AddAccountResult.NoSession:
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign in required.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.Unauthorized });
        }

        audit.Record(new AuditEvent("account.connect", "succeeded", session.Address, clientIp, Details(server.Id, login)));
        return Results.Created($"/api/v1/accounts/{account!.Handle}", ToDto(account, catalog));
    }

    private static async Task<IResult> DisconnectAsync(
        string handle,
        HttpContext http,
        AccountServerCatalog catalog,
        IOptions<AuthOptions> auth,
        SessionService sessions,
        IMailGateway mail,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (!Available(http, catalog, auth))
        {
            return Disabled();
        }

        var session = http.GetSession()!;
        var account = session.Accounts?.FirstOrDefault(a => string.Equals(a.Handle, handle, StringComparison.Ordinal));
        if (account is null || !await sessions.RemoveAccountAsync(session.Id, handle, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "This mailbox is not connected.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.NotFound });
        }

        await mail.ReleaseAsync(SessionService.AccountConnectionId(session.Id, handle), cancellationToken);
        audit.Record(new AuditEvent("account.disconnect", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString(), Details(account.ServerId, account.Login)));
        return Results.NoContent();
    }

    private static IResult TooMany() =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "The most mailboxes are connected. Disconnect one first.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.TooManyAccounts });

    // The server id and the domain of the login: enough to see what was connected where, without a person's address or any password (ADR-0020).
    private static Dictionary<string, string> Details(string serverId, string login) =>
        new() { ["server"] = serverId, ["domain"] = login.Contains('@', StringComparison.Ordinal) ? login[(login.LastIndexOf('@') + 1)..] : string.Empty };
}
