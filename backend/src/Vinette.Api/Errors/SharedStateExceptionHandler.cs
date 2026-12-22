using Microsoft.AspNetCore.Diagnostics;
using Vinette.Api.SharedState;

namespace Vinette.Api.Errors;

/// <summary>
/// The shared state (Redis) that the limits and locks of several instances rely on cannot be reached: 503 with <c>Retry-After</c>. What it guards is
/// refused, not let through, because a limit that opens when its store is away is no limit (ADR-0011).
/// </summary>
public sealed partial class SharedStateExceptionHandler(IProblemDetailsService problemDetails, ILogger<SharedStateExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is SharedStateResetException)
        {
            // Not a wait: it lasts until an administrator acts, so there is no Retry-After.
            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return await problemDetails.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails =
                {
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Title = "Signing in is closed until the administrator looks at it.",
                    Extensions = { ["code"] = ErrorCodes.SharedStateReset },
                },
            });
        }

        if (exception is not SharedStateUnavailableException)
        {
            return false;
        }

        LogUnavailable(logger, exception);
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        httpContext.Response.Headers.RetryAfter = "5";
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "The service is temporarily unavailable. Try again in a moment.",
                Extensions = { ["code"] = ErrorCodes.SharedStateUnavailable },
            },
        });
    }

    // The exception names its type and a short reason, never a connection string.
    [LoggerMessage(Level = LogLevel.Warning, Message = "The shared state is not reachable: the request is refused")]
    private static partial void LogUnavailable(ILogger logger, Exception exception);
}
