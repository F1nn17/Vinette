using Microsoft.AspNetCore.Diagnostics;
using Vinette.Api.Storage;

namespace Vinette.Api.Errors;

/// <summary>
/// A stored document was written by a newer version of Vinette than this one (a rollback after an upgrade, or a volume that a newer instance also writes to), VIN-294: 503 <c>service_unavailable</c>.
/// Nothing is read as damaged, set aside or overwritten; the log says which version was found and which is supported (never the document, the mailbox or the file name), and the way out is in
/// docs/upgrade.md. There is no <c>Retry-After</c>: asking again does not help until the newer version runs again or the older data is restored.
/// </summary>
public sealed partial class StoredDataVersionExceptionHandler(IProblemDetailsService problemDetails, ILogger<StoredDataVersionExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is not UnsupportedDocumentVersionException unsupported)
        {
            return false;
        }

        LogNewer(logger, unsupported.Found, unsupported.Supported);
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "The service is temporarily unavailable. Try again later.",
                Extensions = { ["code"] = ErrorCodes.ServiceUnavailable },
            },
        });
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Stored data of version {Found} was found; this version reads up to {Supported}. Run the newer version again or restore the older data (docs/upgrade.md)")]
    private static partial void LogNewer(ILogger logger, int found, int supported);
}
