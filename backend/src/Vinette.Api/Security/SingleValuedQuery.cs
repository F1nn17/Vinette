using Vinette.Api.Audit;
using Vinette.Api.Errors;

namespace Vinette.Api.Security;

/// <summary>
/// A repeated query parameter is refused on the API (VIN-310, ASVS 5.0 15.3.7). Every parameter of the API holds one value except the
/// folders of a search; reading <c>q=a&amp;q=b</c> as <c>a</c> would let two parties of a request (a proxy that checks the last value, the
/// application that reads the first) see different requests. One rule for all the endpoints, at one place, instead of a check in each.
/// </summary>
public static class SingleValuedQuery
{
    /// <summary>The parameters that are lists: the path (lower case) and the name.</summary>
    private static readonly (string Path, string Name)[] Lists = [("/api/v1/search", "folder"), ("/api/v1/recipients/lookup", "address")];

    /// <summary>Whether <paramref name="name"/> is a list on <paramref name="path"/>: the one that may come more than once.</summary>
    internal static bool IsList(string path, string name) =>
        Lists.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase) && string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>The name of the first parameter that came twice, or null when no one did.</summary>
    internal static string? Repeated(PathString path, IQueryCollection query)
    {
        foreach (var (name, values) in query)
        {
            if (values.Count > 1 && !IsList(path.Value ?? string.Empty, name))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Answers 400 <c>bad_request</c> to a request of the API that repeats a parameter; the name is not echoed (it came from the request).</summary>
    public static IApplicationBuilder UseVinetteSingleValuedQuery(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") && Repeated(context.Request.Path, context.Request.Query) is not null)
            {
                RefusalAuditMiddleware.Mark(context, RefusalReason.RepeatedParameter);
                await Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "A parameter of the request is given more than once.",
                    extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest }).ExecuteAsync(context);
                return;
            }

            await next(context);
        });
    }
}
