using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Scoreboard.WebApp.Observability;

public sealed class TelemetryPrivacyProcessor(bool keepSqlText) : BaseProcessor<Activity>
{
    static readonly string[] SqlTags = ["db.query.text", "db.statement"];
    static readonly string[] ConnectionStringTags = ["db.npgsql.data_source", "db.client.connection.pool.name", "db.connection_string"];

    public override void OnEnd(Activity activity)
    {
        if (!keepSqlText)
        {
            foreach (var tag in SqlTags)
            {
                activity.SetTag(tag, null);
            }
        }

        foreach (var tag in ConnectionStringTags)
        {
            activity.SetTag(tag, null);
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
    public const string Redacted = "[redacted]";

    [GeneratedRegex(@"(https?://[^\s?""'<>]*)\?[^\s""'<>]*", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex UrlWithQuery();

    [GeneratedRegex(@"(?<=\s|^|[""'(\[])(/[^\s?""'<>]*)\?[^\s""'<>]*", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex PathWithQuery();

    [GeneratedRegex(@"(?<name>(?<!cancellation)access_?token|id_?token|refresh_?token|(?<!cancellation)token|password|passwd|pwd|secret|client_?secret|api[_-]?key|apikey|authorization|cookie)(?<sep>[""']?\s*[:=]\s*[""']?)(?<value>(?:Bearer|Basic)\s+[^\s&""',;]+|[^\s&""',;]+)",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex NamedSecret();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex Credentials();

    [GeneratedRegex(@"token|password|passwd|secret|authorization|api[_-]?key|apikey|cookie", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 250)]
    private static partial Regex SecretName();

    static readonly string[] QueryAttributeNames = ["QueryString", "url.query", "http.query", "query_string"];

    public static string? Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        try
        {
            if (text.Contains('?', StringComparison.Ordinal))
            {
                text = PathWithQuery().Replace(UrlWithQuery().Replace(text, "$1"), "$1");
            }

            text = NamedSecret().Replace(text, m => $"{m.Groups["name"].Value}{m.Groups["sep"].Value}{Redacted}");
            return Credentials().Replace(text, m => $"{m.Groups[1].Value} {Redacted}");
        }
        catch (RegexMatchTimeoutException)
        {
            return Redacted;
        }
    }

    public override void OnEnd(LogRecord data)
    {
        var sqlLog = !keepSqlText
            && data.CategoryName?.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal) == true;

        data.Body = sqlLog ? "[sql omitted]" : Scrub(data.Body);
        data.FormattedMessage = sqlLog ? "[sql omitted]" : Scrub(data.FormattedMessage);

        var attributes = new List<KeyValuePair<string, object?>>(data.Attributes?.Count ?? 3);
        foreach (var attribute in data.Attributes ?? [])
        {
            attributes.Add(new(attribute.Key, ScrubAttribute(attribute.Key, attribute.Value, sqlLog)));
        }

        if (data.Exception is { } exception)
        {
            attributes.Add(new("exception.type", exception.GetType().FullName));
            attributes.Add(new("exception.message", sqlLog ? "[sql omitted]" : Scrub(exception.Message)));
            attributes.Add(new("exception.stacktrace", sqlLog ? "[sql omitted]" : Scrub(exception.ToString())));
            data.Exception = null;
        }

        data.Attributes = attributes;
    }

    static object? ScrubAttribute(string key, object? value, bool sqlLog)
    {
        if (value is null)
        {
            return null;
        }

        if (sqlLog && key is "commandText" or "{OriginalFormat}")
        {
            return string.Empty;
        }

        if (key == "{OriginalFormat}")
        {
            return value;
        }

        if (Array.Exists(QueryAttributeNames, n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase)))
        {
            return string.Empty;
        }

        try
        {
            if (SecretName().IsMatch(key))
            {
                return Redacted;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return Redacted;
        }

        return value is string text ? Scrub(text) : value;
    }
}
