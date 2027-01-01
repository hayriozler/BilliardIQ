using System.Net;
using System.Net.Sockets;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Scoreboard.WebApp.Observability;

public static class MetricsExtensions
{
    public const string PortSetting = "Metrics:PrometheusPort";

    public static int? ResolvePort(string? value)
    {
        return int.TryParse(value, out var port) && port is >= 1 and <= 65535 ? port : null;
    }

    public static WebApplicationBuilder AddPrometheusMetrics(this WebApplicationBuilder builder)
    {
        var raw = builder.Configuration[PortSetting];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return builder;
        }

        var port = ResolvePort(raw);
        if (port is null)
        {
            builder.Services.AddSingleton(new MetricsSkipped($"{PortSetting} value '{raw}' is not a port between 1 and 65535"));
            return builder;
        }

        if (!CanBind(port.Value))
        {
            builder.Services.AddSingleton(new MetricsSkipped($"port {port} cannot be bound"));
            return builder;
        }

        var host = OperatingSystem.IsWindows() ? "localhost" : "+";

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService("billiardiq-webapp"))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("Npgsql")
                .AddPrometheusHttpListener(o => o.ConfigureHttpListener = (_, listener) =>
                {
                    listener.Prefixes.Clear();
                    listener.Prefixes.Add($"http://{host}:{port}/metrics/");
                }));

        return builder;
    }

    public static void WarnIfMetricsSkipped(this WebApplication app)
    {
        var skipped = app.Services.GetService<MetricsSkipped>();
        if (skipped is not null)
        {
            app.Logger.LogWarning("Prometheus metrics are disabled: {Reason}.", skipped.Reason);
        }
    }

    static bool CanBind(int port)
    {
        try
        {
            var probe = new TcpListener(IPAddress.Any, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public sealed record MetricsSkipped(string Reason);
}
