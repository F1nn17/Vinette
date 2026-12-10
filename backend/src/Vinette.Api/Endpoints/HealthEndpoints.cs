using System.Reflection;

namespace Vinette.Api.Endpoints;

public sealed record HealthResponse(string Status, string Version);

public static class HealthEndpoints
{
    public static readonly string ProductVersion = ResolveVersion();

    public static IEndpointRouteBuilder MapHealth(this IEndpointRouteBuilder api)
    {
        api.MapGet("/health", () => new HealthResponse("ok", ProductVersion))
            .AllowAnonymous()
            .WithName("GetHealth")
            .WithTags("System");

        // For an orchestrator (VIN-163): "live" says the process runs (restart it if not); "ready" says it can take requests (leave it out of the
        // balancing if not): the session store answers and the data can be written. The answer names no part and no cause: it is open to everyone.
        api.MapGet("/health/live", () => new HealthResponse("ok", ProductVersion))
            .AllowAnonymous()
            .WithName("GetHealthLive")
            .WithTags("System");
        api.MapGet(
                "/health/ready",
                async (IEnumerable<IReadinessCheck> checks, CancellationToken cancellationToken) =>
                {
                    foreach (var check in checks)
                    {
                        if (!await check.IsReadyAsync(cancellationToken).ConfigureAwait(false))
                        {
                            return Results.Json(new HealthResponse("unavailable", ProductVersion), statusCode: StatusCodes.Status503ServiceUnavailable);
                        }
                    }

                    return Results.Ok(new HealthResponse("ok", ProductVersion));
                })
            .AllowAnonymous()
            .WithName("GetHealthReady")
            .WithTags("System");
        return api;
    }

    private static string ResolveVersion()
    {
        var info = typeof(HealthEndpoints).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        // Strip SourceLink build metadata ("1.2.3+commit").
        return info?.Split('+')[0] ?? "0.0.0";
    }
}
