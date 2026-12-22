using Vinette.Api.Errors;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

/// <summary>What a request made with a token is marked with, and who may use what (VIN-234).</summary>
public static class AppTokenAuth
{
    private const string ItemKey = "Vinette.AppToken";
    private const string LimitedKey = "Vinette.AppToken.RateLimited";

    /// <summary>The token a request was authenticated with; null for a cookie session or no authentication.</summary>
    public static PresentedToken? Of(HttpContext context) => context.Items.TryGetValue(ItemKey, out var value) ? value as PresentedToken : null;

    internal static void Set(HttpContext context, PresentedToken token) => context.Items[ItemKey] = token;

    internal static void MarkRateLimited(HttpContext context, int retryAfterSeconds) => context.Items[LimitedKey] = retryAfterSeconds;

    internal static bool IsRateLimited(HttpContext context) => context.Items.ContainsKey(LimitedKey);

    internal static int RetryAfterOf(HttpContext context) => context.Items.TryGetValue(LimitedKey, out var value) && value is int seconds ? seconds : 60;

    /// <summary>The endpoints (by name) a token may call. Anything else is refused: a new endpoint is closed to tokens until it is named here.</summary>
    internal static readonly HashSet<string> ReadEndpoints = new(StringComparer.Ordinal)
    {
        "GetMe", "GetFolders", "GetQuota", "ListMessages", "GetMessage", "GetMessageHeaders", "DownloadMessageSource", "DownloadAttachment", "DownloadAttachmentsArchive",
        "SearchMessages", "GetConversation", "GetLabels", "ListLabeledMessages", "ExportFolder",
        // Open endpoints that say nothing about a user:
        "GetHealth", "GetHealthLive", "GetHealthReady", "GetCsrfToken", "GetAuthConfig",
    };

    internal static readonly HashSet<string> SendEndpoints = new(StringComparer.Ordinal) { "SendMessage" };

    internal static bool Allows(AppTokenScope scope, string? endpointName) =>
        endpointName is not null && (ReadEndpoints.Contains(endpointName) || (scope == AppTokenScope.Send && SendEndpoints.Contains(endpointName)));
}

/// <summary>
/// After routing and authentication: a request made with a token is let through only to the endpoints its rights cover (<see cref="AppTokenAuth.Allows"/>), and only so often
/// (<c>AppTokens:MaxRequestsPerMinute</c>). Cookie sessions are not touched.
/// </summary>
public sealed class AppTokenScopeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, AppTokenService tokens, IProblemDetailsService problems)
    {
        if (AppTokenAuth.Of(context) is not { } presented)
        {
            await next(context);
            return;
        }

        var name = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.EndpointNameMetadata>()?.EndpointName;
        if (!AppTokenAuth.Allows(presented.Record.Scope, name))
        {
            await RejectAsync(context, problems, StatusCodes.Status403Forbidden, "This token does not allow that.", ErrorCodes.TokenScope);
            return;
        }

        var decision = await tokens.AllowRequestAsync(presented.Session.Id, context.RequestAborted);
        if (!decision.Allowed)
        {
            context.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Vinette.Api.Endpoints.AppMetrics.RequestRefused("token_rate_limited");
            await RejectAsync(context, problems, StatusCodes.Status429TooManyRequests, "Too many requests with this token. Try again in a minute.", ErrorCodes.TokenRateLimited);
            return;
        }

        await next(context);
    }

    private static async Task RejectAsync(HttpContext context, IProblemDetailsService problems, int status, string title, string code)
    {
        context.Response.StatusCode = status;
        _ = await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = { Status = status, Title = title, Extensions = { ["code"] = code } },
        });
    }
}
