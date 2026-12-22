using System.Globalization;
using Microsoft.Extensions.Primitives;
using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>What a search across folders found: the same shape as a page of a list, with no next page.</summary>
/// <param name="Items">The newest matches, newest first; the folder is part of each id.</param>
/// <param name="Next">Always absent: a search is one page.</param>
/// <param name="Total">How many are in <c>Items</c>.</param>
/// <param name="Truncated">There may be more matches than shown (a limit or the time ran out): narrow the search.</param>
/// <param name="FoldersSearched">In how many folders the mail server was asked.</param>
public sealed record SearchResponse(IReadOnlyList<MessageListItemDto> Items, string? Next, int Total, bool Truncated, int FoldersSearched);

/// <summary>
/// Search across folders (VIN-217): <c>GET /api/v1/search</c> with any of <c>q</c> (words), <c>in</c> (<c>all</c>, <c>from</c>, <c>subject</c>, <c>body</c>),
/// <c>folder</c> (repeat for several; without it every folder except the trash and spam), <c>from</c>, <c>since</c> and <c>before</c> (<c>yyyy-MM-dd</c>),
/// <c>minSize</c> and <c>maxSize</c> (bytes), <c>attachment</c>, <c>unread</c>, <c>flagged</c> (<c>true</c>) and <c>limit</c> (up to 200).
/// At least one condition is needed. The same text of parameters is what a saved search keeps.
/// </summary>
public static class SearchEndpoints
{
    public static IEndpointRouteBuilder MapSearch(this IEndpointRouteBuilder api)
    {
        api.MapGet("/search", SearchAsync)
            .WithName("SearchMessages")
            .WithTags("Mail")
            .Produces<SearchResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    /// <summary>The longest text of parameters a saved search may keep.</summary>
    public const int MaxQueryLength = 1000;

    private static readonly HashSet<string> Known = new(["q", "in", "folder", "from", "since", "before", "minSize", "maxSize", "attachment", "unread", "flagged", "limit"], StringComparer.Ordinal);

    /// <summary>Reads the parameters of a search; false with the reason when they are not usable.</summary>
    public static bool TryParse(IReadOnlyDictionary<string, StringValues> query, out MessageSearchRequest request, out string error)
    {
        request = null!;
        error = string.Empty;
        foreach (var key in query.Keys)
        {
            if (!Known.Contains(key))
            {
                error = $"{key} is not a search parameter.";
                return false;
            }
        }

        string? One(string key) => query.TryGetValue(key, out var v) && v.Count > 0 ? v[0] : null;

        if (!TryWords(One("q"), out var terms, out error)
            || !TryScope(One("in"), out var scope, out error)
            || !TryFolders(query, out var folders, out error)
            || !TryFrom(One("from"), out var from, out error)
            || !TryRanges(One("since"), One("before"), One("minSize"), One("maxSize"), out var ranges, out error)
            || !TryFlags(One("attachment"), One("unread"), One("flagged"), out var flags, out error)
            || !TryLimit(One("limit"), out var limit, out error))
        {
            return false;
        }

        request = new MessageSearchRequest(folders, terms, scope, from, ranges.Since, ranges.Before, ranges.Min, ranges.Max, flags.Attachment, flags.Unread, flags.Flagged, limit);
        if (!request.HasCondition)
        {
            error = "A search needs at least one condition.";
            return false;
        }

        return true;
    }

    private static bool TryWords(string? q, out IReadOnlyList<string>? terms, out string error)
    {
        terms = null;
        error = string.Empty;
        if (q is { Length: > MessageSearch.MaxLength })
        {
            error = $"q must be at most {MessageSearch.MaxLength} characters.";
            return false;
        }

        terms = MessageSearch.Terms(q);
        if (terms is { Count: > MessageSearch.MaxTerms })
        {
            error = $"q must have at most {MessageSearch.MaxTerms} words.";
            return false;
        }

        return true;
    }

    private static bool TryScope(string? text, out MessageSearchScope scope, out string error)
    {
        error = string.Empty;
        var named = text switch
        {
            null or "all" => MessageSearchScope.All,
            "from" => MessageSearchScope.From,
            "subject" => MessageSearchScope.Subject,
            "body" => MessageSearchScope.Body,
            _ => (MessageSearchScope?)null,
        };
        scope = named ?? default;
        if (named is null)
        {
            error = "in must be all, from, subject or body.";
            return false;
        }

        return true;
    }

    /// <summary>The named folders, each once; null (every folder) if none is named.</summary>
    private static bool TryFolders(IReadOnlyDictionary<string, StringValues> query, out List<string>? folders, out string error)
    {
        folders = null;
        error = string.Empty;
        if (!query.TryGetValue("folder", out var wanted))
        {
            return true;
        }

        List<string> named = [.. wanted.Where(f => !string.IsNullOrEmpty(f)).Select(f => f!).Distinct(StringComparer.Ordinal)];
        if (named.Count > MessageSearchRequest.MaxFolders || named.Any(f => f.Length > 500 || f.Any(char.IsControl)))
        {
            error = $"folder must name at most {MessageSearchRequest.MaxFolders} folders.";
            return false;
        }

        folders = named.Count > 0 ? named : null;
        return true;
    }

    private static bool TryFrom(string? text, out string? from, out string error)
    {
        error = string.Empty;
        var trimmed = text?.Trim();
        from = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        if (trimmed is { Length: > MessageSearchRequest.MaxFromLength } || trimmed?.Any(char.IsControl) == true)
        {
            error = $"from must be at most {MessageSearchRequest.MaxFromLength} characters.";
            return false;
        }

        return true;
    }

    private static bool TryRanges(string? sinceText, string? beforeText, string? minText, string? maxText, out (DateOnly? Since, DateOnly? Before, long? Min, long? Max) ranges, out string error)
    {
        ranges = default;
        error = string.Empty;
        if (!TryDay(sinceText, out var since) || !TryDay(beforeText, out var before))
        {
            error = "since and before must be days as yyyy-MM-dd.";
            return false;
        }

        if (!TrySize(minText, out var min) || !TrySize(maxText, out var max) || (min is { } lo && max is { } hi && lo > hi))
        {
            error = "minSize and maxSize must be sizes in bytes, the first not more than the second.";
            return false;
        }

        ranges = (since, before, min, max);
        return true;
    }

    private static bool TryFlags(string? attachmentText, string? unreadText, string? flaggedText, out (bool Attachment, bool Unread, bool Flagged) flags, out string error)
    {
        flags = default;
        error = string.Empty;
        if (!TryFlag(attachmentText, out var attachment) || !TryFlag(unreadText, out var unread) || !TryFlag(flaggedText, out var flagged))
        {
            error = "attachment, unread and flagged must be true or false.";
            return false;
        }

        flags = (attachment, unread, flagged);
        return true;
    }

    private static bool TryLimit(string? text, out int limit, out string error)
    {
        error = string.Empty;
        limit = MessageSearchRequest.DefaultLimit;
        if (text is not null && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MessageSearchRequest.MaxLimit))
        {
            error = $"limit must be between 1 and {MessageSearchRequest.MaxLimit}.";
            return false;
        }

        return true;
    }

    private static bool TryDay(string? text, out DateOnly? day)
    {
        day = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        day = parsed;
        return true;
    }

    private static bool TrySize(string? text, out long? size)
    {
        size = null;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed > 1L << 40)
        {
            return false;
        }

        size = parsed;
        return true;
    }

    private static bool TryFlag(string? text, out bool flag)
    {
        flag = false;
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (!bool.TryParse(text, out flag))
        {
            return false;
        }

        return true;
    }

    private static async Task<IResult> SearchAsync(HttpContext http, IMailGateway gateway, SessionService sessions, CancellationToken cancellationToken)
    {
        var query = http.Request.Query.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (!TryParse(query, out var request, out var error))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: error, extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        var result = await gateway.ExecuteAsync(http.GetMailCredentials(sessions), (session, token) => session.SearchMessagesAsync(request, token), cancellationToken);
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new SearchResponse([.. result.Items.Select(MessageListEndpoints.ToDto)], null, result.Items.Count, result.Truncated, result.FoldersSearched));
    }
}
