using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenTelemetry;
using Serilog;
using Serilog.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Scoreboard.Client.Services;

public static class Telemetry
{
    public static bool IsEnabled(IConfiguration configuration) => !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

    public static void Configure(WebApplicationBuilder builder, LoggerProviderCollection? serilogProviders)
    {
        if (serilogProviders is null)
        {
            return;
        }

        var development = builder.Environment.IsDevelopment();

        builder.Logging.ClearProviders();
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = false;
            logging.AddProcessor(new LogPrivacyProcessor(development));
        });

#pragma warning disable ASP0012
        builder.Host.ConfigureServices(services => services.AddSingleton<ILoggerFactory>(provider =>
        {
            foreach (var logProvider in provider.GetServices<ILoggerProvider>())
            {
                serilogProviders.AddProvider(logProvider);
            }

            return new SerilogLoggerFactory(Log.Logger, false, serilogProviders);
        }));
#pragma warning restore ASP0012

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("scoreboard-client"))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("Microsoft.EntityFrameworkCore"))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddEntityFrameworkCoreInstrumentation()
                .AddProcessor(new TelemetryPrivacyProcessor(development)))
            .UseOtlpExporter();
    }
}

public sealed class TelemetryPrivacyProcessor(bool keepSqlText) : BaseProcessor<Activity>
{
    private static readonly string[] SqlTags = ["db.query.text", "db.statement"];

    public override void OnEnd(Activity activity)
    {
        if (!keepSqlText)
        {
            foreach (var tag in SqlTags)
            {
                activity.SetTag(tag, null);
            }
        }

        activity.SetTag("url.query", null);
        activity.SetTag("http.query", null);

        foreach (var tag in new[] { "url.full", "http.url", "http.target" })
        {
            if (activity.GetTagItem(tag) is string url && url.Contains('?'))
            {
                activity.SetTag(tag, url[..url.IndexOf('?')]);
            }
        }
    }
}

public sealed partial class LogPrivacyProcessor(bool keepSqlText) : BaseProcessor<LogRecord>
{
    [GeneratedRegex(@"\?[^\s""']*")]
    private static partial Regex QueryString();

    [GeneratedRegex(@"(?i)(access_token|token|password|secret|api_key|authorization|cookie|bearer)([=:\s]+)[^\s&;,""']+")]
    private static partial Regex Secret();

    private static string? Scrub(string? text) => text is null ? null : Secret().Replace(QueryString().Replace(text, string.Empty), "$1$2[redacted]");

    public override void OnEnd(LogRecord data)
    {
        var sqlLog = !keepSqlText && data.CategoryName?.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal) == true;
        data.FormattedMessage = sqlLog ? "[sql omitted]" : Scrub(data.FormattedMessage);
        data.Body = sqlLog ? "[sql omitted]" : Scrub(data.Body);

        var attributes = new List<KeyValuePair<string, object?>>();
        foreach (var attribute in data.Attributes ?? [])
        {
            if (attribute.Key.StartsWith("exception.", StringComparison.Ordinal))
            {
                continue;
            }

            attributes.Add(attribute.Key is "QueryString" or "url.query" or "http.query" || (sqlLog && attribute.Key is "commandText" or "{OriginalFormat}")
                ? new(attribute.Key, string.Empty)
                : new(attribute.Key, attribute.Value is string text ? Scrub(text) : attribute.Value));
        }

        if (data.Exception is { } ex)
        {
            attributes.Add(new("exception.type", ex.GetType().FullName));
            attributes.Add(new("exception.message", Scrub(ex.Message)));
            attributes.Add(new("exception.stacktrace", Scrub(ex.ToString())));
            data.Exception = null;
        }

        data.Attributes = attributes;
    }
}
