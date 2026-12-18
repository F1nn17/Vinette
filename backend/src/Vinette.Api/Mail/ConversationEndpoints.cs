using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>The messages of one conversation (VIN-215): the same shape as a search, oldest first.</summary>
/// <param name="Items">The messages of the conversation from all folders but the trash and spam, oldest first; the open message is among them.</param>
/// <param name="Truncated">There were more messages than are shown, or a folder could not be searched in time.</param>
public sealed record ConversationResponse(IReadOnlyList<MessageListItemDto> Items, bool Truncated);

/// <summary><c>GET /api/v1/messages/{id}/conversation</c>: the other messages of a conversation, wherever they lie (replies in "Sent", the first message in the archive).</summary>
public static class ConversationEndpoints
{
    public static IEndpointRouteBuilder MapConversation(this IEndpointRouteBuilder api)
    {
        api.MapGet("/messages/{id}/conversation", ConversationAsync)
            .WithName("GetConversation")
            .WithTags("Mail")
            .Produces<ConversationResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static async Task<IResult> ConversationAsync(MessageId id, HttpContext http, IMailGateway gateway, SessionService sessions, CancellationToken cancellationToken)
    {
        var result = await gateway.ExecuteAsync(http.GetMailCredentials(sessions), (session, token) => session.GetConversationAsync(id, token), cancellationToken);
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new ConversationResponse([.. result.Items.Select(MessageListEndpoints.ToDto)], result.Truncated));
    }
}
