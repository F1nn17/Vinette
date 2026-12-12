using Microsoft.AspNetCore.Diagnostics;
using Vinette.Api.Oidc;

namespace Vinette.Api.Errors;

/// <summary>
/// The identity provider of the SSO mode cannot renew a token that has run out: 503 with <c>Retry-After</c>. The session is kept (it is not the user's
/// fault, and the provider may be back in a moment); it is not a sign-out.
/// </summary>
public sealed partial class IdentityProviderExceptionHandler(IProblemDetailsService problemDetails, ILogger<IdentityProviderExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is not IdentityProviderUnavailableException)
        {
            return false;
        }

        LogUnavailable(logger, exception.Message);
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        httpContext.Response.Headers.RetryAfter = "10";
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "The sign-in service is temporarily unavailable. Try again in a moment.",
                Extensions = { ["code"] = ErrorCodes.IdentityProviderUnavailable },
            },
        });
    }

    // The message names what failed, never a token.
    [LoggerMessage(Level = LogLevel.Warning, Message = "The identity provider cannot be reached to renew a token: {Reason}")]
    private static partial void LogUnavailable(ILogger logger, string reason);
}
