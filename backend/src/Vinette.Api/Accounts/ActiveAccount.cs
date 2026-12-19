using System.Security.Claims;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Accounts;

/// <summary>The extra mailbox a request is for (VIN-247): the account of the session and the servers it is on.</summary>
public sealed record ActiveAccount(SessionAccount Account, MailRoute Route)
{
    private const string ItemKey = "Vinette.ActiveAccount";

    /// <summary>The header with which the browser says which of the connected mailboxes a request is for; absent means the mailbox the user signed in with.</summary>
    public const string HeaderName = "X-Vinette-Account";

    /// <summary>The same for what a link opens and a header cannot be set on (a download of an attachment): the query parameter <c>account</c>, for GET only.</summary>
    public const string QueryName = "account";

    /// <summary>The account of the request, or null for the mailbox the user signed in with.</summary>
    public static ActiveAccount? Of(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) ? value as ActiveAccount : null;

    internal static void Set(HttpContext context, ActiveAccount account) => context.Items[ItemKey] = account;

    /// <summary>The route of a configured server: the only way hosts reach a connection of an extra account.</summary>
    public static MailRoute RouteOf(AccountServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return new MailRoute(server.Id, server.ImapHost, server.ImapPort, server.ImapSecurity, server.SmtpHost, server.SmtpPort, server.SmtpSecurity);
    }
}

/// <summary>
/// Reads <see cref="ActiveAccount.HeaderName"/> and, when the session has that account, makes the request one for that mailbox: the mail credentials of the
/// request (<see cref="MailRequestExtensions.GetMailCredentials"/>) and the name of the user (the key of everything kept per mailbox: settings, files, limits)
/// become those of the account. Requests about the signed-in user himself (<c>/me</c>, <c>/auth</c>, <c>/accounts</c>) always stay on the mailbox he signed in with.
/// A name that is not an account of this session is refused (409), never answered from the main mailbox: the screen would show the wrong one.
/// </summary>
public sealed class ActiveAccountMiddleware(RequestDelegate next)
{
    private static readonly string[] PrimaryOnly = ["/api/v1/me", "/api/v1/auth", "/api/v1/accounts", "/api/v1/csrf", "/api/v1/health"];

    public async Task InvokeAsync(HttpContext context, AccountServerCatalog catalog, IProblemDetailsService problems)
    {
        var header = context.Request.Headers[ActiveAccount.HeaderName].ToString();
        if (header.Length == 0 && HttpMethods.IsGet(context.Request.Method))
            header = context.Request.Query[ActiveAccount.QueryName].ToString();
        if (header.Length > 0 && context.GetSession() is { } session && !IsPrimaryOnly(context.Request.Path))
        {
            var account = session.Accounts?.FirstOrDefault(a => string.Equals(a.Handle, header, StringComparison.Ordinal));
            var server = account is null ? null : catalog.Find(account.ServerId);
            if (account is null || server is null)
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                _ = await problems.TryWriteAsync(new ProblemDetailsContext
                {
                    HttpContext = context,
                    ProblemDetails =
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "This mailbox is not connected any more.",
                        Extensions = { ["code"] = ErrorCodes.AccountNotConnected },
                    },
                });
                return;
            }

            ActiveAccount.Set(context, new ActiveAccount(account, ActiveAccount.RouteOf(server)));
            var key = MailboxKey.Of(account.Login) + MailCredentials.KeySeparator + account.ServerId;
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, key)], SessionAuth.Scheme));
        }

        await next(context);
    }

    private static bool IsPrimaryOnly(PathString path) =>
        PrimaryOnly.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
}
