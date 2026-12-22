using System.Security.Cryptography;
using System.Text;
using Vinette.Api.Audit;
using Vinette.Api.Errors;
using Vinette.Api.Oidc;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Auth;

/// <summary>One session of the mailbox, as its owner sees it. No address of the network and no place.</summary>
/// <param name="Id">A name for this session in the call that ends it; it is not the cookie and opens nothing.</param>
/// <param name="Browser">The browser, when it was recognised.</param>
/// <param name="System">The operating system, when it was recognised.</param>
/// <param name="SignedInAt">When the person signed in.</param>
/// <param name="LastActiveAt">The last request made with this session.</param>
/// <param name="Current">Whether it is the session that asks.</param>
public sealed record OwnSession(string Id, string? Browser, string? System, DateTimeOffset SignedInAt, DateTimeOffset LastActiveAt, bool Current);

public sealed record OwnSessionsResponse(IReadOnlyList<OwnSession> Items);

/// <summary>The sessions of one's own mailbox and ending one of them (VIN-331, ASVS 5.0 7.5.2).</summary>
internal static class OwnSessionEndpoints
{
    public static RouteGroupBuilder MapOwnSessions(this RouteGroupBuilder auth)
    {
        auth.MapGet("/sessions", ListAsync)
            .WithName("ListOwnSessions")
            .Produces<OwnSessionsResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        auth.MapDelete("/sessions/{id}", EndAsync)
            .WithName("EndOwnSession")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
        return auth;
    }

    /// <summary>The session id is what the cookie holds, so only its hash leaves the server.</summary>
    private static string NameOf(string sessionId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));

    private static async Task<OwnSessionsResponse> ListAsync(HttpContext http, SessionService sessions, TimeProvider time, CancellationToken cancellationToken)
    {
        var current = http.GetSession() ?? throw new InvalidOperationException("The route requires a session.");
        var now = time.GetUtcNow();
        var found = await sessions.ListAsync(current.Address, cancellationToken);
        return new OwnSessionsResponse(
            [.. found
                .Where(s => !sessions.IsExpired(s, now))
                .OrderByDescending(s => s.Id == current.Id)
                .ThenByDescending(s => s.LastSeenAt)
                .Select(s => new OwnSession(NameOf(s.Id), s.Device?.Browser, s.Device?.System, s.CreatedAt, s.LastSeenAt, s.Id == current.Id))]);
    }

    private static async Task<IResult> EndAsync(string id, HttpContext http, SessionService sessions, IMailGateway mail, IAuditLog audit, CancellationToken cancellationToken)
    {
        var current = http.GetSession() ?? throw new InvalidOperationException("The route requires a session.");
        if (id == NameOf(current.Id))
        {
            // Signing out of this device is "Sign out": it clears the cookie and, where asked, signs out at the identity provider too.
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Use sign out for the current session.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        string? chain = null;
        var ended = await sessions.EndSessionsAsync(
            current.Address,
            s =>
            {
                if (s.Id == current.Id || s.Kind == SessionSecretKind.PasswordAwaitingSecondFactor || NameOf(s.Id) != id)
                {
                    return false;
                }

                chain = OidcLogout.ChainOf(sessions, s);
                return true;
            },
            cancellationToken);
        if (ended.Count == 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "There is no such session.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.NotFound });
        }

        if (chain is not null)
        {
            await OidcLogout.ReleaseChainsAsync(http, current.Address, [chain], cancellationToken);
        }

        await mail.ReleaseAsync(ended[0], cancellationToken);
        audit.Record(new AuditEvent("auth.session_ended", "succeeded", current.Address, http.Connection.RemoteIpAddress?.ToString()));
        return Results.NoContent();
    }
}
