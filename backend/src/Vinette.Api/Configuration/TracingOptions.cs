using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Traces of the requests (OpenTelemetry), sent to a collector over OTLP. Off by default: it is on only when <see cref="OtlpEndpoint"/> is set.
/// A trace carries the route template, the method, the status and the duration; never the real path, the query, an address or a header.
/// </summary>
public sealed class TracingOptions : IValidatableObject
{
    public const string SectionName = "Tracing";

    /// <summary>The collector, e.g. <c>http://otel-collector:4317</c> (gRPC). Credentials go in the standard <c>OTEL_EXPORTER_OTLP_HEADERS</c> variable, not here.</summary>
    public string? OtlpEndpoint { get; set; }

    /// <summary>The share of requests that are traced (0 to 1). A request that arrives with a sampled trace of its caller is traced too.</summary>
    [Range(0.0, 1.0)]
    public double SampleRatio { get; set; } = 0.1;

    /// <summary>Also push the metrics (the same ones as at the Prometheus address) to the collector over OTLP. Off by default.</summary>
    public bool ExportMetrics { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(OtlpEndpoint);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && !(Uri.TryCreate(OtlpEndpoint, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            yield return new ValidationResult("Tracing:OtlpEndpoint must be an absolute http or https address.", [nameof(OtlpEndpoint)]);
        }
    }
}
