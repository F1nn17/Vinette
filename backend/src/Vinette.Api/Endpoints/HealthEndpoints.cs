using System.Reflection;

namespace Vinette.Api.Endpoints;

/// <param name="Reason">A fixed code for why the instance is not ready, where one is named (<c>shared_state_reset</c>); absent otherwise.</param>
public sealed record HealthResponse(
    string Status,
    string Version,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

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
        // balancing if not): the session store answers and the data can be written. The answer names no part and no cause: it is open to everyone
        // (but for the reset of the shared state, whose code the refused sign-in shows anyway, VIN-313).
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
                            return Results.Json(new HealthResponse("unavailable", ProductVersion, check.Reason), statusCode: StatusCodes.Status503ServiceUnavailable);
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
