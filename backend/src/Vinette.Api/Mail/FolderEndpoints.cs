using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>One folder as the client sees it. <c>path</c> is the folder's identifier in all routes.</summary>
/// <param name="Path">Full folder name with the server's separators, e.g. "Work/Reports"; "INBOX" for the inbox.</param>
/// <param name="Name">The last part of the path, for display (special folders get localized names on the client).</param>
/// <param name="ParentPath">The folder this one is inside; absent at the top level.</param>
/// <param name="Role">inbox, drafts, sent, archive, junk, trash or other.</param>
/// <param name="CanContainMessages">False for folders that only group others.</param>
/// <param name="Total">Messages in the folder.</param>
/// <param name="Unread">Unread messages in the folder.</param>
/// <param name="Subscribed">The folder is subscribed (shown by default).</param>
/// <param name="Scope">personal (the user's own), otheruser (in another user's mailbox) or shared (a shared mailbox): VIN-228, only with <c>SharedMailboxes:Enabled</c>.</param>
/// <param name="Rights">The IMAP access rights the user has on a folder that is not their own (RFC 4314 letters); absent for their own or when the server does not say.</param>
/// <param name="CanWrite">False when the rights do not allow changing messages in the folder (the client hides the actions then); true for the user's own folders.</param>
public sealed record FolderDto(
    string Path,
    string Name,
    string? ParentPath,
    string Role,
    bool CanContainMessages,
    int Total,
    int Unread,
    bool Subscribed,
    string Scope,
    string? Rights,
    bool CanWrite);

/// <summary>Folders in sidebar order: special folders first, children right after their parent.</summary>
public sealed record FoldersResponse(IReadOnlyList<FolderDto> Folders);

/// <summary>Storage use of the mailbox, in bytes.</summary>
public sealed record StorageDto(long UsedBytes, long LimitBytes);

/// <summary>Mailbox quota. <c>storage</c> is absent when the server does not report one: show nothing then.</summary>
public sealed record QuotaResponse(StorageDto? Storage);

/// <summary>A folder to make.</summary>
/// <param name="Name">The name (1 to 100 characters; not "/", "\", ".", "*", "%" or control characters).</param>
/// <param name="Parent">The path of the folder to make it in; absent or empty: at the top level.</param>
public sealed record CreateFolderBody(string? Name, string? Parent);

/// <summary>A change to a folder: only what is present is changed.</summary>
/// <param name="Name">A new name.</param>
/// <param name="Parent">The path of the folder to move it into; an empty text moves it to the top level; absent keeps it where it is.</param>
/// <param name="Subscribed">Whether the folder is shown in the sidebar (subscribed).</param>
public sealed record UpdateFolderBody(string? Name, string? Parent, bool? Subscribed);

/// <summary>The folder after it was made or changed.</summary>
/// <param name="Path">Its path now (it changes with a new name or place).</param>
public sealed record FolderPathDto(string Path);

/// <summary>What marking a folder as read did.</summary>
/// <param name="Marked">How many messages were unread.</param>
public sealed record MarkedReadResult(int Marked);

/// <summary>What emptying a folder did.</summary>
/// <param name="Deleted">How many messages were deleted for good.</param>
public sealed record EmptyFolderResult(int Deleted);

public static class FolderEndpoints
{
    public static IEndpointRouteBuilder MapFolders(this IEndpointRouteBuilder api)
    {
        api.MapGet("/folders", GetFoldersAsync)
            .WithName("GetFolders")
            .WithTags("Mail")
            .Produces<FoldersResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPost("/folders/{folder}/empty", EmptyAsync)
            .WithName("EmptyFolder")
            .WithTags("Mail")
            .Produces<EmptyFolderResult>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPost("/folders", CreateAsync)
            .WithName("CreateFolder")
            .WithTags("Mail")
            .Produces<FolderPathDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPatch("/folders/{folder}", UpdateAsync)
            .WithName("UpdateFolder")
            .WithTags("Mail")
            .Produces<FolderPathDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapDelete("/folders/{folder}", DeleteAsync)
            .WithName("DeleteFolder")
            .WithTags("Mail")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapPost("/folders/{folder}/read", MarkReadAsync)
            .WithName("MarkFolderRead")
            .WithTags("Mail")
            .Produces<MarkedReadResult>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapGet("/quota", GetQuotaAsync)
            .WithName("GetQuota")
            .WithTags("Mail")
            .Produces<QuotaResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>A folder name the server and the sidebar can live with: 1 to 100 characters, none of the separators and wildcards, no control characters, not "INBOX".</summary>
    public static bool ValidName(string? name) =>
        name is { Length: > 0 and <= 100 }
        && name.Trim() == name
        && !name.Any(c => char.IsControl(c) || c is '/' or '\\' or '.' or '*' or '%')
        && !name.Equals("INBOX", StringComparison.OrdinalIgnoreCase);

    private sealed record UpdateOutcome(int Status, string? Path, string Code);

    /// <summary>Makes a folder (201 with its path). 400 for a bad name, 404 if the parent is not there, 409 <c>folder_exists</c>.</summary>
    private static async Task<IResult> CreateAsync(CreateFolderBody body, HttpContext http, IMailGateway gateway, SessionService sessions, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var name = body.Name?.Trim();
        if (!ValidName(name))
        {
            return Problem(StatusCodes.Status400BadRequest, "The name must be 1 to 100 characters without / \\ . * % and is not INBOX.", ErrorCodes.BadRequest);
        }

        var credentials = http.GetMailCredentials(sessions);
        var path = await gateway.ExecuteAsync(credentials, (session, token) => session.CreateFolderAsync(string.IsNullOrEmpty(body.Parent) ? null : body.Parent, name!, token), cancellationToken);
        audit.Record(new Vinette.Api.Audit.AuditEvent("folder.create", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
        return Results.Created($"/api/v1/folders/{Uri.EscapeDataString(path)}", new FolderPathDto(path));
    }

    /// <summary>
    /// Renames, moves or (un)subscribes a folder. The folders the mailbox needs cannot be renamed or moved (409 <c>folder_protected</c>); a folder cannot be moved
    /// into itself (400); 409 <c>folder_exists</c> when the name is taken at the target.
    /// </summary>
    private static async Task<IResult> UpdateAsync(string folder, UpdateFolderBody body, HttpContext http, IMailGateway gateway, SessionService sessions, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        if (body.Name is not null && !ValidName(body.Name.Trim()))
        {
            return Problem(StatusCodes.Status400BadRequest, "The name must be 1 to 100 characters without / \\ . * % and is not INBOX.", ErrorCodes.BadRequest);
        }

        var credentials = http.GetMailCredentials(sessions);
        var result = await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token));
                var current = folders.FirstOrDefault(f => string.Equals(f.Path, folder, StringComparison.Ordinal));
                if (current is null)
                {
                    return new UpdateOutcome(StatusCodes.Status404NotFound, null, ErrorCodes.NotFound);
                }

                var wantsMove = body.Name is not null || body.Parent is not null;
                if (wantsMove && current.Role != FolderRole.Other)
                {
                    return new UpdateOutcome(StatusCodes.Status409Conflict, null, ErrorCodes.FolderProtected);
                }

                var path = current.Path;
                if (wantsMove)
                {
                    var parent = body.Parent is null ? current.ParentPath : body.Parent.Length == 0 ? null : body.Parent;
                    if (parent is not null && (string.Equals(parent, current.Path, StringComparison.Ordinal) || IsInside(folders, parent, current.Path)))
                    {
                        return new UpdateOutcome(StatusCodes.Status400BadRequest, null, ErrorCodes.BadRequest);
                    }

                    if (parent is not null && !folders.Any(f => string.Equals(f.Path, parent, StringComparison.Ordinal)))
                    {
                        return new UpdateOutcome(StatusCodes.Status404NotFound, null, ErrorCodes.NotFound);
                    }

                    path = await session.MoveFolderAsync(current.Path, parent, body.Name?.Trim() ?? current.Name, token);
                }

                if (body.Subscribed is { } subscribed && subscribed != current.Subscribed)
                {
                    await session.SetFolderSubscribedAsync(path, subscribed, token);
                }

                return new UpdateOutcome(StatusCodes.Status200OK, path, string.Empty);
            },
            cancellationToken);
        if (result.Status != StatusCodes.Status200OK)
        {
            return Problem(result.Status, result.Status switch { StatusCodes.Status404NotFound => "There is no such folder.", StatusCodes.Status409Conflict => "This folder cannot be renamed or moved.", _ => "A folder cannot be moved into itself." }, result.Code);
        }

        audit.Record(new Vinette.Api.Audit.AuditEvent("folder.update", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
        return Results.Ok(new FolderPathDto(result.Path!));
    }

    private static bool IsInside(IReadOnlyList<MailFolderInfo> folders, string candidate, string ancestor)
    {
        var byPath = folders.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var at = candidate;
        for (var steps = 0; steps < 64 && byPath.TryGetValue(at, out var f) && f.ParentPath is { } up; steps++)
        {
            if (string.Equals(up, ancestor, StringComparison.Ordinal))
            {
                return true;
            }

            at = up;
        }

        return false;
    }

    /// <summary>
    /// Deletes a folder of the user's own with all its messages (there is no way back, so the client asks first). The folders the mailbox needs: 409
    /// <c>folder_protected</c>; a folder with folders inside: 409 <c>folder_has_subfolders</c>.
    /// </summary>
    private static async Task<IResult> DeleteAsync(string folder, HttpContext http, IMailGateway gateway, SessionService sessions, Vinette.Api.Audit.IAuditLog audit, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        var code = await gateway.ExecuteAsync(
            credentials,
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token));
                var current = folders.FirstOrDefault(f => string.Equals(f.Path, folder, StringComparison.Ordinal));
                if (current is null)
                {
                    return ErrorCodes.NotFound;
                }

                if (current.Role != FolderRole.Other)
                {
                    return ErrorCodes.FolderProtected;
                }

                if (folders.Any(f => string.Equals(f.ParentPath, current.Path, StringComparison.Ordinal)))
                {
                    return ErrorCodes.FolderHasSubfolders;
                }

                await session.DeleteFolderAsync(current.Path, token);
                return null;
            },
            cancellationToken);
        switch (code)
        {
            case null:
                audit.Record(new Vinette.Api.Audit.AuditEvent("folder.delete", "succeeded", credentials.Address, http.Connection.RemoteIpAddress?.ToString()));
                return Results.NoContent();
            case ErrorCodes.NotFound:
                return Problem(StatusCodes.Status404NotFound, "There is no such folder.", code);
            case ErrorCodes.FolderProtected:
                return Problem(StatusCodes.Status409Conflict, "This folder is needed by the mailbox and cannot be deleted.", code);
            default:
                return Problem(StatusCodes.Status409Conflict, "Move or delete the folders inside it first.", code);
        }
    }

    /// <summary>Marks every message of the folder as read.</summary>
    private static async Task<IResult> MarkReadAsync(string folder, HttpContext http, IMailGateway gateway, SessionService sessions, CancellationToken cancellationToken)
    {
        var marked = await gateway.ExecuteAsync(http.GetMailCredentials(sessions), (session, token) => session.MarkFolderReadAsync(folder, token), cancellationToken);
        return Results.Ok(new MarkedReadResult(marked));
    }

    /// <summary>
    /// Deletes every message of the trash or of the spam folder for good (there is no way back). Any other folder: 409 <c>not_in_trash</c>.
    /// </summary>
    /// <param name="folder">The folder's path (URL-encoded, "/" as %2F).</param>
    private static async Task<IResult> EmptyAsync(string folder, HttpContext http, IMailGateway gateway, SessionService sessions, CancellationToken cancellationToken)
    {
        var deleted = await gateway.ExecuteAsync(
            http.GetMailCredentials(sessions),
            async (session, token) =>
            {
                var folders = FolderRoleGuesser.Complete(await session.GetFoldersAsync(token)); // the same roles as the sidebar shows
                return folders.Any(f => f.Role is FolderRole.Trash or FolderRole.Junk && f.CanContainMessages && string.Equals(f.Path, folder, StringComparison.Ordinal))
                    ? await session.EmptyFolderAsync(folder, token)
                    : (int?)null;
            },
            cancellationToken);
        return deleted is null
            ? Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Only the trash and the spam folder can be emptied.",
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.NotInTrash })
            : Results.Ok(new EmptyFolderResult(deleted.Value));
    }

    private static async Task<QuotaResponse> GetQuotaAsync(
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        CancellationToken cancellationToken)
    {
        var quota = await gateway.ExecuteAsync(
            http.GetMailCredentials(sessions),
            (session, token) => session.GetQuotaAsync(token),
            cancellationToken);
        return new QuotaResponse(quota is null ? null : new StorageDto(quota.UsedBytes, quota.LimitBytes));
    }

    private static async Task<FoldersResponse> GetFoldersAsync(
        HttpContext http,
        IMailGateway gateway,
        SessionService sessions,
        CancellationToken cancellationToken)
    {
        var folders = await gateway.ExecuteAsync(
            http.GetMailCredentials(sessions),
            (session, token) => session.GetFoldersAsync(token),
            cancellationToken);
        return new FoldersResponse([.. FolderOrder.Sort(FolderRoleGuesser.Complete(folders)).Select(ToDto)]);
    }

    private static FolderDto ToDto(MailFolderInfo folder) => new(
        folder.Path,
        folder.Name,
        folder.ParentPath,
        folder.Role.ToString().ToLowerInvariant(),
        folder.CanContainMessages,
        folder.Total,
        folder.Unread,
        folder.Subscribed,
        folder.Scope.ToString().ToLowerInvariant(),
        folder.Rights,
        folder.CanWrite);
}
