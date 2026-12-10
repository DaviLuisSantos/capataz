using Capataz.Core;
using Capataz.Core.Telemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Capataz.Server;

public static class TelemetryExtensions
{
    /// <summary>
    /// Registers OpenTelemetry tracing with an OTLP exporter for the "Capataz" activity source, but only when
    /// <c>Capataz:Telemetry:Otlp:Endpoint</c> is set. Without it nothing is registered: no exporter, no listener, so the
    /// spans in Core cost nothing.
    /// </summary>
    public static IServiceCollection AddCapatazTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        var otlp = new OtlpOptions();
        configuration.GetSection($"{CapatazOptions.Section}:{nameof(CapatazOptions.Telemetry)}:{nameof(TelemetryOptions.Otlp)}").Bind(otlp);
        if (string.IsNullOrWhiteSpace(otlp.Endpoint) || !Uri.TryCreate(otlp.Endpoint.Trim(), UriKind.Absolute, out var endpoint))
            return services;

        var http = string.Equals(otlp.Protocol, "http", StringComparison.OrdinalIgnoreCase);
        if (http && !endpoint.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal))
            endpoint = new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/v1/traces");

        var serviceName = string.IsNullOrWhiteSpace(otlp.ServiceName) ? "capataz" : otlp.ServiceName.Trim();
        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName))
            .WithTracing(t => t
                .AddSource(CapatazTelemetry.SourceName)
                .AddOtlpExporter(e =>
                {
                    e.Endpoint = endpoint;
                    e.Protocol = http ? OtlpExportProtocol.HttpProtobuf : OtlpExportProtocol.Grpc;
                    if (!string.IsNullOrWhiteSpace(otlp.Headers))
                        e.Headers = otlp.Headers;
                }));
        return services;
    }
}
