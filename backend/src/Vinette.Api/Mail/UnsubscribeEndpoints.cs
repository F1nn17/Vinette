using Vinette.Api.Audit;
using Vinette.Api.Errors;
using Vinette.Api.Mail.Images;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>How the reader can leave the mailing list a message came from.</summary>
/// <param name="Method">
/// <c>one_click</c>: the application leaves the list for the reader (one request from the server, RFC 8058); <c>mail</c>: the application sends the short mail
/// the list asks for, in the reader's name; <c>link</c>: only a web page of the sender is offered, to be opened by the reader.
/// </param>
/// <param name="Target">Where it goes: the site's name (<c>one_click</c>, <c>link</c>) or the address of the list (<c>mail</c>).</param>
/// <param name="Link">The page to open (<c>link</c> only, always https).</param>
public sealed record UnsubscribeDto(string Method, string Target, string? Link);

/// <summary>What was done.</summary>
/// <param name="Method"><c>one_click</c> or <c>mail</c>.</param>
/// <param name="Copy">For <c>mail</c>: what became of the copy in the "Sent" folder (<c>saved</c>, <c>no_sent_folder</c> or <c>failed</c>); absent for <c>one_click</c>.</param>
public sealed record UnsubscribeResultDto(string Method, string? Copy = null);

/// <summary>
/// Leaving a mailing list in one click (VIN-218): <c>POST /messages/{id}/unsubscribe</c>. Only the reader's press does anything; the address comes from
/// the message on the server, never from the request, so the request cannot point the server anywhere. A web address is posted to by the server (public
/// addresses only, no redirect, no cookies), never by the browser; a <c>mailto:</c> way sends a short mail that counts against the sending limits and
/// is kept in "Sent" like any mail the reader sends. The subject and the text of that mail are fixed (<c>unsubscribe</c>): the <c>subject</c> and <c>body</c>
/// of the <c>mailto:</c> link are chosen by the sender of the list and are never sent in the reader's name (VNT-21).
/// </summary>
public static class UnsubscribeEndpoints
{
    public static IEndpointRouteBuilder MapUnsubscribe(this IEndpointRouteBuilder api)
    {
        api.MapPost("/messages/{id}/unsubscribe", UnsubscribeAsync)
            .WithName("UnsubscribeFromList")
            .WithTags("Mail")
            .Produces<UnsubscribeResultDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>What to offer for a message: one click when the sender allows it and the application may post, else the mail, else the page.</summary>
    /// <param name="info">What the message's headers say.</param>
    /// <param name="postAllowed">Whether the application may post to a web address (see <see cref="IUnsubscribePoster.Enabled"/>).</param>
    public static UnsubscribeDto? Offer(UnsubscribeInfo? info, bool postAllowed)
    {
        if (info is null)
        {
            return null;
        }

        if (info.OneClick && postAllowed)
        {
            return new UnsubscribeDto("one_click", info.Links[0].Host, null);
        }

        if (info.Mail is { } mail)
        {
            return new UnsubscribeDto("mail", mail.Address, null);
        }

        return info.Links.Count > 0 ? new UnsubscribeDto("link", info.Links[0].Host, info.Links[0].AbsoluteUri) : null;
    }

    private static async Task<IResult> UnsubscribeAsync(
        MessageId id,
        HttpContext http,
        SessionService sessions,
        IMailGateway gateway,
        IMessageParser parser,
        IMessageComposer composer,
        IOutgoingMail outgoing,
        ISendLimiter limiter,
        IUnsubscribePoster poster,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        var source = await gateway.ExecuteAsync(credentials, (session, token) => session.GetMessageAsync(id, token), cancellationToken);
        ParsedMessage parsed;
        using (var stream = new MemoryStream(source.Content, writable: false))
        {
            parsed = await parser.ParseAsync(stream, cancellationToken);
        }

        var offer = Offer(parsed.Unsubscribe, poster.Enabled);
        if (offer is null or { Method: "link" } || parsed.Unsubscribe is not { } info)
        {
            return Problem(StatusCodes.Status400BadRequest, "This message offers no way to leave the list that the application can do.", ErrorCodes.BadRequest);
        }

        var ip = http.Connection.RemoteIpAddress?.ToString();
        if (offer.Method == "one_click")
        {
            var done = await poster.PostAsync(info.Links[0], cancellationToken);
            audit.Record(new AuditEvent("message.unsubscribe", done ? "succeeded" : "failed", credentials.Address, ip, new Dictionary<string, string> { ["method"] = "one_click", ["host"] = info.Links[0].Host.ToLowerInvariant() }));
            return done
                ? Results.Ok(new UnsubscribeResultDto("one_click"))
                : Problem(StatusCodes.Status502BadGateway, "The sender did not accept the request to leave the list.", ErrorCodes.UnsubscribeFailed);
        }

        // The mail goes out in the reader's name, so it counts against the same limits as one the reader writes.
        if (await limiter.TryAcquireAsync(credentials.Address, 1, cancellationToken) is { } wait)
        {
            return SendRateLimiter.Refusal(wait, http);
        }

        // The domain of the list (never the whole address) and whether it is outside the mailbox's own domain, as for the forwarding of mail.
        var listDomain = SenderIdentity.DomainOf(info.Mail!.Address).ToLowerInvariant();
        var details = new Dictionary<string, string>
        {
            ["method"] = "mail",
            ["domain"] = listDomain,
            ["external"] = string.Equals(listDomain, SenderIdentity.DomainOf(credentials.Address), StringComparison.OrdinalIgnoreCase) ? "false" : "true",
        };

        SendOutcome outcome;
        try
        {
            // The subject and the text the list asked for are not used: only the address counts (VNT-21).
            var mail = composer.ComposeUnsubscribe(new UnsubscribeRequest(new MailAddressInfo(string.Empty, credentials.Address), new UnsubscribeMail(info.Mail.Address, null, null)));
            outcome = await outgoing.SendComposedAsync(credentials, mail, cancellationToken);
        }
        catch (ArgumentException)
        {
            return Problem(StatusCodes.Status400BadRequest, "The address of the list is not an address.", ErrorCodes.BadRequest);
        }
        catch (MailRejectedException)
        {
            audit.Record(new AuditEvent("message.unsubscribe", "failed", credentials.Address, ip, details));
            return Problem(StatusCodes.Status422UnprocessableEntity, "The mail server refused the mail.", ErrorCodes.SendRefused);
        }
        catch (MailUnavailableException unavailable) when (unavailable.MessageMayHaveBeenSent)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "The connection broke while the mail was being handed over; it may have been sent.", ErrorCodes.SendUncertain);
        }

        audit.Record(new AuditEvent("message.unsubscribe", "succeeded", credentials.Address, ip, details));
        return Results.Ok(new UnsubscribeResultDto("mail", SendEndpoints.CopyName(outcome.Copy)));
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
