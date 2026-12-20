using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

/// <summary>The webhook of a token as the user sees it (the secret is never here).</summary>
public sealed record WebhookDto(string Url, bool IncludeSender, bool IncludeSubject, bool Disabled);

/// <summary>A token as the user sees it (the secret is never here).</summary>
public sealed record TokenDto(string Id, string Name, string Scope, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastUsedAt, WebhookDto? Webhook);

/// <summary>The tokens of the user and what may be set.</summary>
/// <param name="Items">Live tokens, oldest first.</param>
/// <param name="WebhooksEnabled">Whether webhooks can be set (<c>Webhooks:Enabled</c>).</param>
/// <param name="MaxLifetimeDays">The longest a token may live.</param>
public sealed record TokensResponse(IReadOnlyList<TokenDto> Items, bool WebhooksEnabled, int MaxLifetimeDays);

/// <summary>A token to make.</summary>
/// <param name="Name">1 to 60 characters.</param>
/// <param name="Scope">"read" or "send".</param>
/// <param name="ExpiresInDays">How long it lives, 1 to the maximum; 90 when absent.</param>
/// <param name="Password">The mailbox password, asked again: a token keeps the means to open the mailbox, so it is made only by someone who knows it.</param>
public sealed record CreateTokenBody(string? Name, string? Scope, int? ExpiresInDays, string? Password);

/// <summary>The token made. <c>Token</c> is the secret and is shown only here; it cannot be read again.</summary>
public sealed record CreatedTokenResponse(string Token, TokenDto Item);

/// <summary>A webhook to set.</summary>
/// <param name="Url">An https address of a public host.</param>
/// <param name="IncludeSender">Put the sender's address in the call.</param>
/// <param name="IncludeSubject">Put the subject in the call.</param>
public sealed record WebhookBody(string? Url, bool IncludeSender, bool IncludeSubject);

/// <summary>The webhook set. <c>Secret</c> signs the calls and is shown only here.</summary>
public sealed record WebhookSetResponse(string Secret, TokenDto Item);

/// <summary>
/// Tokens for scripts and integrations and their webhooks (VIN-234, ADR-0030): <c>/api/v1/tokens</c>. Only a signed-in browser session manages them; a token can never reach these
/// (<see cref="AppTokenAuth"/> names what a token may call, and this is not in it).
/// </summary>
public static class TokenEndpoints
{
    private const int DefaultDays = 90;

    public static IEndpointRouteBuilder MapAppTokens(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/tokens").WithTags("Tokens");
        group.MapGet(string.Empty, ListAsync).WithName("ListAppTokens").Produces<TokensResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost(string.Empty, CreateAsync).WithName("CreateAppToken").Produces<CreatedTokenResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status429TooManyRequests);
        group.MapDelete("/{id}", RevokeAsync).WithName("RevokeAppToken").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPut("/{id}/webhook", SetWebhookAsync).WithName("SetAppTokenWebhook").Produces<WebhookSetResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/{id}/webhook", RemoveWebhookAsync).WithName("RemoveAppTokenWebhook").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult Disabled() => Problem(StatusCodes.Status404NotFound, "Tokens for scripts are not available.", ErrorCodes.AppTokensDisabled);

    /// <summary>The session of the browser that may manage tokens: a password session, of the main mailbox, not a token.</summary>
    private static Session? Manager(HttpContext http, AppTokenService tokens, IOptions<AuthOptions> auth) =>
        tokens.Enabled && auth.Value.Mode == AuthMode.Password && AppTokenAuth.Of(http) is null && Vinette.Api.Accounts.ActiveAccount.Of(http) is null && http.GetSession() is { Kind: SessionSecretKind.Password } session
            ? session
            : null;

    private static TokenDto ToDto(AppTokenRecord t) =>
        new(t.Id, t.Name, t.Scope == AppTokenScope.Send ? "send" : "read", t.CreatedAt, t.ExpiresAt, t.LastUsedAt, t.Webhook is { } w ? new WebhookDto(w.Url, w.IncludeSender, w.IncludeSubject, w.DisabledAt is not null) : null);

    private static async Task<IResult> ListAsync(HttpContext http, AppTokenService tokens, IAppTokenStore store, IOptions<AuthOptions> auth, IOptions<WebhooksOptions> webhooks, TimeProvider time, CancellationToken cancellationToken)
    {
        if (Manager(http, tokens, auth) is not { } session)
        {
            return Disabled();
        }

        var now = time.GetUtcNow();
        var items = (await store.ListAsync(session.Address, cancellationToken)).Where(t => t.ExpiresAt > now).Select(ToDto).ToList();
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new TokensResponse(items, webhooks.Value.Enabled, (int)tokens.Settings.MaxLifetime.TotalDays));
    }

    private static async Task<IResult> CreateAsync(CreateTokenBody body, HttpContext http, AppTokenService tokens, SessionService sessions, IOptions<AuthOptions> auth, IAuditLog audit, IOutgoingMail outgoing, Vinette.Api.SharedState.ISendLimiter limiter, CancellationToken cancellationToken)
    {
        if (Manager(http, tokens, auth) is not { } session)
        {
            return Disabled();
        }

        var name = body.Name?.Trim();
        var scope = body.Scope switch { "read" => AppTokenScope.Read, "send" => AppTokenScope.Send, _ => (AppTokenScope?)null };
        var maxDays = (int)tokens.Settings.MaxLifetime.TotalDays;
        var days = body.ExpiresInDays ?? Math.Min(DefaultDays, maxDays);
        if (name is not { Length: > 0 and <= 60 } || name.Any(char.IsControl) || scope is null || days < 1 || days > maxDays || string.IsNullOrEmpty(body.Password))
        {
            return Problem(StatusCodes.Status400BadRequest, "Give the token a name (up to 60 characters), choose what it may do, and how long it lives.", ErrorCodes.ValidationFailed);
        }

        var attempt = await tokens.AllowPasswordTryAsync(session.Address, cancellationToken);
        if (!attempt.Allowed)
        {
            http.Response.Headers.RetryAfter = attempt.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return Problem(StatusCodes.Status429TooManyRequests, "Too many tries. Wait a minute.", ErrorCodes.TokenRateLimited);
        }

        if (!sessions.HoldsPassword(session, body.Password))
        {
            audit.Record(new AuditEvent("token.create", "failed", session.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["reason"] = "wrong_password" }));
            return Problem(StatusCodes.Status400BadRequest, "The password is not right.", ErrorCodes.WrongPassword);
        }

        var (result, record, text) = await tokens.CreateAsync(session, name, scope.Value, TimeSpan.FromDays(days), cancellationToken);
        if (result == AddTokenResult.TooMany || record is null || text is null)
        {
            return Problem(StatusCodes.Status409Conflict, "There are too many tokens. Remove one first.", ErrorCodes.TooManyTokens);
        }

        audit.Record(new AuditEvent("token.create", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string>
        {
            ["token"] = record.Id,
            ["scope"] = record.Scope.ToString(),
            ["days"] = days.ToString(CultureInfo.InvariantCulture),
        }));
        await TokenNotices.TokenCreatedAsync(record.Name, ToDto(record).Scope, days, sessions.ToMailCredentials(session), outgoing, limiter, cancellationToken);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Created($"/api/v1/tokens/{record.Id}", new CreatedTokenResponse(text, ToDto(record)));
    }

    private static async Task<IResult> RevokeAsync(string id, HttpContext http, AppTokenService tokens, IAppTokenStore store, IMailGateway mail, WebhookRunner runner, IOptions<AuthOptions> auth, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Manager(http, tokens, auth) is not { } session)
        {
            return Disabled();
        }

        var record = (await store.ListAsync(session.Address, cancellationToken)).FirstOrDefault(t => t.Id == id);
        if (record is null || !await tokens.RevokeAsync(session.Address, id, cancellationToken))
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such token.", ErrorCodes.NotFound);
        }

        var connection = tokens.ConnectionIdOf(record);
        await mail.ReleaseAsync(connection, cancellationToken);
        await runner.ForgetAsync(connection, cancellationToken);
        audit.Record(new AuditEvent("token.revoke", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["token"] = id }));
        return Results.NoContent();
    }

    private static async Task<IResult> SetWebhookAsync(string id, WebhookBody body, HttpContext http, AppTokenService tokens, IAppTokenStore store, ICredentialProtector protector, WebhookRunner runner, IOptions<AuthOptions> auth, IOptions<WebhooksOptions> webhooks, IAuditLog audit, SessionService sessions, IOutgoingMail outgoing, Vinette.Api.SharedState.ISendLimiter limiter, CancellationToken cancellationToken)
    {
        if (Manager(http, tokens, auth) is not { } session)
        {
            return Disabled();
        }

        if (!webhooks.Value.Enabled)
        {
            return Problem(StatusCodes.Status404NotFound, "Webhooks are not available.", ErrorCodes.WebhooksDisabled);
        }

        var address = WebhookAddress.Validate(body.Url, webhooks.Value.AllowedPorts);
        if (address is null)
        {
            return Problem(StatusCodes.Status400BadRequest, "The address must be a web address that starts with https:// and belongs to a public site.", ErrorCodes.WebhookAddressRefused);
        }

        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var updated = await store.UpdateAsync(
            session.Address,
            id,
            t => t with { Webhook = new AppTokenWebhook(address.AbsoluteUri, protector.Protect(secret).ToArray(), body.IncludeSender, body.IncludeSubject, DateTimeOffset.UtcNow) },
            cancellationToken);
        if (updated is null)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such token.", ErrorCodes.NotFound);
        }

        await runner.ForgetAsync(tokens.ConnectionIdOf(updated), cancellationToken);
        audit.Record(new AuditEvent("webhook.set", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["token"] = id, ["host"] = address.IdnHost }));
        await TokenNotices.WebhookSetAsync(updated.Name, address.IdnHost, sessions.ToMailCredentials(session), outgoing, limiter, cancellationToken);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new WebhookSetResponse(secret, ToDto(updated)));
    }

    private static async Task<IResult> RemoveWebhookAsync(string id, HttpContext http, AppTokenService tokens, IAppTokenStore store, WebhookRunner runner, IOptions<AuthOptions> auth, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Manager(http, tokens, auth) is not { } session)
        {
            return Disabled();
        }

        var updated = await store.UpdateAsync(session.Address, id, t => t with { Webhook = null }, cancellationToken);
        if (updated is null)
        {
            return Problem(StatusCodes.Status404NotFound, "There is no such token.", ErrorCodes.NotFound);
        }

        await runner.ForgetAsync(tokens.ConnectionIdOf(updated), cancellationToken);
        audit.Record(new AuditEvent("webhook.remove", "succeeded", session.Address, http.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["token"] = id }));
        return Results.NoContent();
    }
}
