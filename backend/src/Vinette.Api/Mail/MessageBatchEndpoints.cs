using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>One action on several messages.</summary>
/// <param name="Ids">The messages, 1 to 100, all of one folder (identifiers from the list).</param>
/// <param name="Action"><c>archive</c>, <c>spam</c>, <c>notspam</c> (back to the inbox), <c>trash</c>, <c>move</c> (with <c>to</c>), <c>read</c>, <c>unread</c>, <c>flag</c>, <c>unflag</c> or <c>delete</c> (for good; only for messages in the trash, otherwise 409 <c>not_in_trash</c>).</param>
/// <param name="To">For <c>move</c>: the folder's <c>path</c>.</param>
public sealed record MessageBatchRequest(IReadOnlyList<string>? Ids, string? Action, string? To);

/// <summary>A message of the batch after it was moved.</summary>
/// <param name="From">Its identifier before.</param>
/// <param name="Id">Its identifier in the new folder; absent if the mail server does not say it.</param>
public sealed record BatchMovedDto(string From, string? Id);

/// <summary>What the batch did.</summary>
/// <param name="Changed">How many messages were changed; fewer than asked if some were no longer there.</param>
/// <param name="Folder">For a move: the folder the messages are in now.</param>
/// <param name="Moved">For a move: each moved message with its new identifier, so that the move can be undone.</param>
public sealed record MessageBatchResultDto(int Changed, string? Folder, IReadOnlyList<BatchMovedDto> Moved);

/// <summary>
/// Actions on the messages selected in the list (VIN-073). One request takes at most <see cref="MessageBatch.MaxMessages"/>
/// messages of one folder and is one command to the mail server per change (a set of UIDs), so a batch is as quick as one message.
/// </summary>
public static class MessageBatchEndpoints
{
    private static readonly Dictionary<string, FolderRole> RoleActions = new(StringComparer.Ordinal)
    {
        ["archive"] = FolderRole.Archive,
        ["spam"] = FolderRole.Junk,
        ["notspam"] = FolderRole.Inbox,
        ["trash"] = FolderRole.Trash,
    };

    private static readonly Dictionary<string, MessageFlagChange> FlagActions = new(StringComparer.Ordinal)
    {
        ["read"] = new MessageFlagChange(true, null),
        ["unread"] = new MessageFlagChange(false, null),
        ["flag"] = new MessageFlagChange(null, true),
        ["unflag"] = new MessageFlagChange(null, false),
    };

    public static IEndpointRouteBuilder MapMessageBatch(this IEndpointRouteBuilder api)
    {
        api.MapPost("/messages/batch", BatchAsync)
            .WithName("ChangeMessages")
            .WithTags("Mail")
            .Produces<MessageBatchResultDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>Archives, marks as spam, trashes, moves or marks several messages of one folder at once.</summary>
    private static async Task<IResult> BatchAsync(MessageBatchRequest? request, HttpContext http, IMailGateway gateway, SessionService sessions, CancellationToken cancellationToken)
    {
        var (ids, refusal) = ReadIds(request);
        if (refusal is not null)
        {
            return refusal;
        }

        var action = request!.Action ?? string.Empty;
        var credentials = http.GetMailCredentials(sessions);

        if (FlagActions.TryGetValue(action, out var change))
        {
            var changed = await gateway.ExecuteAsync(credentials, (session, token) => session.UpdateFlagsOfManyAsync(ids, change, token), cancellationToken);
            return Results.Ok(new MessageBatchResultDto(changed.Count, null, []));
        }

        if (action == "delete")
        {
            return await DeleteForGoodAsync(ids, credentials, gateway, cancellationToken);
        }

        if (action == "move")
        {
            return await MoveToFolderAsync(ids, request.To, credentials, gateway, cancellationToken);
        }

        return RoleActions.TryGetValue(action, out var role)
            ? await MoveToRoleAsync(ids, role, credentials, gateway, cancellationToken)
            : Problem(StatusCodes.Status400BadRequest, "action must be archive, spam, notspam, trash, move, read, unread, flag, unflag or delete.", ErrorCodes.BadRequest);
    }

    /// <summary>The messages a request names, or why it is refused.</summary>
    private static (List<MessageId> Ids, IResult? Refusal) ReadIds(MessageBatchRequest? request)
    {
        var ids = new List<MessageId>();
        if ((request?.Ids?.Count ?? 0) > MessageBatch.MaxMessages)
        {
            // Before any of them is parsed: a request of a hundred thousand ids costs no more than one of a hundred and one.
            return (ids, Problem(StatusCodes.Status400BadRequest, $"At most {MessageBatch.MaxMessages} messages can be changed at once.", ErrorCodes.BadRequest));
        }

        foreach (var text in request?.Ids ?? [])
        {
            if (!MessageId.TryParse(text, null, out var id))
            {
                return (ids, Problem(StatusCodes.Status400BadRequest, "An id is not a message id.", ErrorCodes.BadRequest));
            }

            ids.Add(id);
        }

        return MessageBatch.IsValid(ids, out var problem) ? (ids, null) : (ids, Problem(StatusCodes.Status400BadRequest, problem!, ErrorCodes.BadRequest));
    }

    /// <summary>For good, and only from the trash: anything else is first moved there, from where it can still be brought back.</summary>
    private static async Task<IResult> DeleteForGoodAsync(List<MessageId> ids, MailCredentials credentials, IMailGateway gateway, CancellationToken cancellationToken)
    {
        var deleted = await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token));
                return folders.Any(f => f.Role == FolderRole.Trash && SameFolder(f.Path, ids[0].Folder))
                    ? await session.DeleteMessagesPermanentlyAsync(ids, token)
                    : (int?)null;
            },
            cancellationToken);
        return deleted is null
            ? Problem(StatusCodes.Status409Conflict, "Only messages in the trash can be deleted for good; move them to the trash first.", ErrorCodes.NotInTrash)
            : Results.Ok(new MessageBatchResultDto(deleted.Value, null, []));
    }

    private static async Task<IResult> MoveToFolderAsync(List<MessageId> ids, string? target, MailCredentials credentials, IMailGateway gateway, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(target) || target.Length > 1024 || target.Any(char.IsControl))
        {
            return Problem(StatusCodes.Status400BadRequest, "A move must say the folder to move to (to).", ErrorCodes.BadRequest);
        }

        if (SameFolder(ids[0].Folder, target))
        {
            return Problem(StatusCodes.Status400BadRequest, "The messages are already in that folder.", ErrorCodes.BadRequest);
        }

        var moved = await gateway.ExecuteAsync(credentials, (session, token) => session.MoveMessagesAsync(ids, target, token), cancellationToken);
        return Results.Ok(Result(moved, target));
    }

    /// <summary>Moves to the folder the mailbox has for the action (the archive, the spam, the trash, the inbox).</summary>
    private static async Task<IResult> MoveToRoleAsync(List<MessageId> ids, FolderRole role, MailCredentials credentials, IMailGateway gateway, CancellationToken cancellationToken)
    {
        var (folder, result) = await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token)); // the same roles as the sidebar shows
                var to = folders.FirstOrDefault(f => f.Role == role && f.CanContainMessages);
                if (to is null || SameFolder(ids[0].Folder, to.Path))
                {
                    return (to?.Path, (IReadOnlyList<MovedMessage>?)null);
                }

                return (to.Path, await session.MoveMessagesAsync(ids, to.Path, token));
            },
            cancellationToken);

        return (folder, result) switch
        {
            (null, _) => Problem(StatusCodes.Status409Conflict, "The mailbox has no folder for this action.", ErrorCodes.NoTargetFolder),
            (_, null) => Problem(StatusCodes.Status400BadRequest, "The messages are already in that folder.", ErrorCodes.BadRequest),
            _ => Results.Ok(Result(result, folder)),
        };
    }

    private static MessageBatchResultDto Result(IReadOnlyList<MovedMessage> moved, string folder) =>
        new(moved.Count, folder, [.. moved.Select(m => new BatchMovedDto(m.From.ToString(), m.To?.ToString()))]);

    private static bool SameFolder(string a, string b) =>
        string.Equals(a, b, StringComparison.Ordinal) || (IsInbox(a) && IsInbox(b));

    private static bool IsInbox(string path) => string.Equals(path, "INBOX", StringComparison.OrdinalIgnoreCase);

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
