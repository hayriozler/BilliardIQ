# Observability (OpenTelemetry, optional)

Scoreboard.Client can send traces, metrics and logs over OTLP. It is off by default.

## Turn it on

Set `OTEL_EXPORTER_OTLP_ENDPOINT` (for example `http://localhost:4317`, or `http://localhost:4318` with
`OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`) before starting the app. `OTEL_SERVICE_NAME` overrides the service name
(default `scoreboard-client`). The Aspire dashboard standalone container is a convenient receiver on a development machine.

**With the variable unset nothing is registered or exported and the app behaves as before.** The deploy, compose and
kiosk files do not set it. The Raspberry Pi has no internet, so leave it unset there unless a receiver is on the local network.

## What is exported

| Source | Signal |
|---|---|
| ASP.NET Core requests | traces, metrics |
| `HttpClient` calls (remote sync and pull) | traces, metrics |
| .NET runtime (GC, thread pool, exceptions) | metrics |
| EF Core commands (SQLite) | traces |
| EF Core own meter (`Microsoft.EntityFrameworkCore`) | metrics |
| `ILogger` / Serilog events | logs |

Code: `Scoreboard.Client/Services/Telemetry.cs`, called from `Program.cs`.

## Logging is unchanged

Serilog still writes Error and above only, to the console and the daily file. OTel receives the events that Serilog's minimum
level lets through (`Logging:LogLevel`, `Error` in production), so enabling export adds no disk writes and no new console output.
The default .NET console logger is removed while export is on.

## Privacy

- SQL parameter values, request bodies and headers (including `Authorization`) are never recorded.
- SQL text is exported only when `ASPNETCORE_ENVIRONMENT` is `Development` (`TelemetryPrivacyProcessor` removes `db.query.text` otherwise).
- Query strings are removed from spans (`url.query`, the part after `?` of `url.full`).
- Logs are scrubbed before the exporter (`LogPrivacyProcessor`): query strings are cut from the message and string attributes,
  `QueryString` is emptied, and the value after `token`, `access_token`, `password`, `secret`, `api_key`, `authorization`, `cookie` or `Bearer`
  becomes `[redacted]`. Exceptions are exported as scrubbed `exception.*` attributes. Redaction is pattern based; it cannot find a
  secret with no name in front of it.
- EF Core command log events (only present if the log level is lowered to Information) have their SQL text replaced outside Development.
- Do not put personal data (player names) into span tags or log scopes; use ids.
