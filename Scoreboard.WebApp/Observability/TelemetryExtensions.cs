using System.Reflection;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Scoreboard.WebApp.Observability;

public static class TelemetryExtensions
{
    public const string Namespace = "billiardiq";
    public const string ServiceName = "billiardiq-webapp";
    public const string ActivitySourceName = "Scoreboard.WebApp";
    public const string EndpointSetting = "OTEL_EXPORTER_OTLP_ENDPOINT";

    public static bool IsEnabled(IConfiguration configuration) => !string.IsNullOrWhiteSpace(configuration[EndpointSetting]);

    public static WebApplicationBuilder AddTelemetry(this WebApplicationBuilder builder)
    {
        if (!IsEnabled(builder.Configuration))
        {
            return builder;
        }

        var development = builder.Environment.IsDevelopment();

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.AddProcessor(new LogPrivacyProcessor(development));
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => ConfigureResource(
                resource,
                builder.Configuration["OTEL_SERVICE_NAME"],
                builder.Configuration["OTEL_RESOURCE_ATTRIBUTES"],
                builder.Environment.EnvironmentName,
                Assembly.GetEntryAssembly()))
            .WithMetrics(metrics => metrics
                .SetExemplarFilter(ExemplarFilterType.TraceBased)
                .AddPrivacyViews()
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddNpgsqlInstrumentation()
                .AddMeter("Microsoft.EntityFrameworkCore")
                .AddMeter(ActivitySourceName))
            .WithTracing(tracing => tracing
                .AddSource(ActivitySourceName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddNpgsql()
                .AddEntityFrameworkCoreInstrumentation()
                .AddProcessor(new TelemetryPrivacyProcessor(development)))
            .UseOtlpExporter();

        return builder;
    }

    public static void ConfigureResource(
        ResourceBuilder resource, string? serviceName, string? resourceAttributes, string environmentName, Assembly? assembly)
    {
        var given = ParseAttributes(resourceAttributes);

        var name = !string.IsNullOrWhiteSpace(serviceName) ? serviceName
            : given.GetValueOrDefault("service.name") is { Length: > 0 } fromAttributes ? fromAttributes
            : ServiceName;

        resource.AddService(
            serviceName: name,
            serviceNamespace: given.GetValueOrDefault("service.namespace") ?? Namespace,
            serviceVersion: given.GetValueOrDefault("service.version") ?? VersionOf(assembly),
            serviceInstanceId: given.GetValueOrDefault("service.instance.id") ?? Guid.NewGuid().ToString());

        resource.AddAttributes(given
            .Where(pair => pair.Key != "service.name")
            .Select(pair => new KeyValuePair<string, object>(pair.Key, pair.Value)));

        if (!given.ContainsKey("deployment.environment.name"))
        {
            resource.AddAttributes([new("deployment.environment.name", environmentName.ToLowerInvariant())]);
        }
    }

    public static Dictionary<string, string> ParseAttributes(string? text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var pair in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = pair.IndexOf('=');
            if (at <= 0)
            {
                continue;
            }

            result[pair[..at].Trim()] = Uri.UnescapeDataString(pair[(at + 1)..].Trim());
        }

        return result;
    }

    static string? VersionOf(Assembly? assembly)
    {
        if (assembly is null)
        {
            return null;
        }

        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();
    }

    public static MeterProviderBuilder AddPrivacyViews(this MeterProviderBuilder metrics) =>
        metrics.AddView(instrument => instrument.Meter.Name == "Npgsql"
            ? new MetricStreamConfiguration { TagKeys = ["db.client.connection.state"] }
            : null);
}
