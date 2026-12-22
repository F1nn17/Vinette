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
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1502", Justification = "Complexity 32 when the limit of 25 was introduced (VIN-316).")]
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

        var q = One("q");
        if (q is { Length: > MessageSearch.MaxLength })
        {
            error = $"q must be at most {MessageSearch.MaxLength} characters.";
            return false;
        }

        var terms = MessageSearch.Terms(q);
        if (terms is { Count: > MessageSearch.MaxTerms })
        {
            error = $"q must have at most {MessageSearch.MaxTerms} words.";
            return false;
        }

        var scope = One("in") switch
        {
            null or "all" => MessageSearchScope.All,
            "from" => MessageSearchScope.From,
            "subject" => MessageSearchScope.Subject,
            "body" => MessageSearchScope.Body,
            _ => (MessageSearchScope?)null,
        };
        if (scope is null)
        {
            error = "in must be all, from, subject or body.";
            return false;
        }

        List<string>? folders = null;
        if (query.TryGetValue("folder", out var wanted))
        {
            folders = [.. wanted.Where(f => !string.IsNullOrEmpty(f)).Select(f => f!).Distinct(StringComparer.Ordinal)];
            if (folders.Count > MessageSearchRequest.MaxFolders || folders.Any(f => f.Length > 500 || f.Any(char.IsControl)))
            {
                error = $"folder must name at most {MessageSearchRequest.MaxFolders} folders.";
                return false;
            }
        }

        var from = One("from")?.Trim();
        if (from is { Length: > MessageSearchRequest.MaxFromLength } || from?.Any(char.IsControl) == true)
        {
            error = $"from must be at most {MessageSearchRequest.MaxFromLength} characters.";
            return false;
        }

        if (!TryDay(One("since"), out var since) || !TryDay(One("before"), out var before))
        {
            error = "since and before must be days as yyyy-MM-dd.";
            return false;
        }

        if (!TrySize(One("minSize"), out var min) || !TrySize(One("maxSize"), out var max) || (min is { } lo && max is { } hi && lo > hi))
        {
            error = "minSize and maxSize must be sizes in bytes, the first not more than the second.";
            return false;
        }

        if (!TryFlag(One("attachment"), out var attachment) || !TryFlag(One("unread"), out var unread) || !TryFlag(One("flagged"), out var flagged))
        {
            error = "attachment, unread and flagged must be true or false.";
            return false;
        }

        var limit = MessageSearchRequest.DefaultLimit;
        if (One("limit") is { } text && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > MessageSearchRequest.MaxLimit))
        {
            error = $"limit must be between 1 and {MessageSearchRequest.MaxLimit}.";
            return false;
        }

        request = new MessageSearchRequest(folders is { Count: > 0 } ? folders : null, terms, scope.Value, string.IsNullOrEmpty(from) ? null : from, since, before, min, max, attachment, unread, flagged, limit);
        if (!request.HasCondition)
        {
            error = "A search needs at least one condition.";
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
