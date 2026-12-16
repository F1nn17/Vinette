using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Vinette.Api.Configuration;

namespace Vinette.Api.Endpoints;

/// <summary>Switches request tracing on when <c>Tracing:OtlpEndpoint</c> is set (see <see cref="TracingOptions"/>).</summary>
public static class TracingSetup
{
    public static IServiceCollection AddVinetteTracing(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(TracingOptions.SectionName).Get<TracingOptions>() ?? new TracingOptions();
        // A wrong address or ratio is reported by the validation of the options at start; here it only means "nothing to set up".
        if (!options.Enabled
            || !Uri.TryCreate(options.OtlpEndpoint, UriKind.Absolute, out var endpoint)
            || options.SampleRatio is < 0 or > 1)
        {
            return services;
        }

        var version = typeof(TracingSetup).Assembly.GetName().Version?.ToString(3) ?? "0";
        _ = services.AddOpenTelemetry().WithTracing(tracing => tracing
            .ConfigureResource(resource => resource.AddService("vinette", serviceVersion: version))
            .AddSource("Microsoft.AspNetCore") // the framework's own spans: no extra instrumentation package
            .AddSource(Vinette.Mail.MailMetrics.ActivitySourceName) // one span per mail server command, with its fixed outcome
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(options.SampleRatio)))
            .AddProcessor(new RequestTagsProcessor())
            .AddOtlpExporter(exporter => exporter.Endpoint = endpoint));

        if (options.ExportMetrics)
        {
            // The same meters as the Prometheus address (Metrics:Enabled), pushed to the collector over OTLP too: for organizations that collect everything there.
            _ = services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("vinette", serviceVersion: version)).WithMetrics(metrics => metrics
                .AddMeter(Vinette.Mail.MailMetrics.MeterName, AppMetrics.MeterName)
                .AddMeter("Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "Microsoft.AspNetCore.Http.Connections", "System.Runtime")
                .AddOtlpExporter(exporter => exporter.Endpoint = endpoint));
        }

        return services;
    }
}

/// <summary>
/// Leaves on a finished span only the tags that are safe to send out: the real path of a request holds folder names and message numbers,
/// the query and the headers can hold anything. An allow-list, so a tag that a later framework version adds is dropped until it is looked at.
/// </summary>
public sealed class RequestTagsProcessor : BaseProcessor<Activity>
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "http.request.method",
        "http.response.status_code",
        "http.route",
        "url.scheme",
        "network.protocol.name",
        "network.protocol.version",
        "error.type",
        "vinette.outcome",
    };

    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        foreach (var tag in data.TagObjects.Select(t => t.Key).Where(key => !Allowed.Contains(key)).ToList())
        {
            _ = data.SetTag(tag, null);
        }
    }
}
