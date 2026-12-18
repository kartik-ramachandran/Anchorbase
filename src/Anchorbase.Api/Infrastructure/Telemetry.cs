using System.Diagnostics;
using System.Diagnostics.Metrics;
using Anchorbase.Api.Data;
using Anchorbase.Api.Storage;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Anchorbase.Api.Infrastructure;

/// <summary>
/// OpenTelemetry: traces, metrics and logs, sent over OTLP to whatever collects them (Grafana, Datadog, Honeycomb,
/// Azure Monitor, an OpenTelemetry Collector). On when OTEL_EXPORTER_OTLP_ENDPOINT is set (the standard variable; the
/// other OTEL_* variables work too), or Anchorbase:Telemetry:Enabled. Besides ASP.NET, outgoing HTTP, the runtime and
/// PostgreSQL, Anchorbase reports what matters to people running it: changes applied, held, decided and refused (from the
/// audit log as it is written), function runs, write times, rate limiting, and audit checks. Labels never carry project ids or row data unless asked (ProjectLabels).
/// </summary>
public static class Telemetry
{
    public const string Name = "Anchorbase";
    private static readonly string Version = typeof(Telemetry).Assembly.GetName().Version?.ToString() ?? "0";

    public static readonly ActivitySource Source = new(Name, Version);
    public static readonly Meter Meter = new(Name, Version);

    /// <summary>
    /// Every audit entry, by action (record.created, proposal.created, proposal.approved, key.paused…) and the kind of
    /// actor: changes applied, held, decided and expired, all in one series.
    /// </summary>
    public static readonly Counter<long> AuditEntries = Meter.CreateCounter<long>("anchorbase.audit.entries", "{entry}", "Audit entries written, by action and kind of actor.");
    public static readonly Counter<long> Refused = Meter.CreateCounter<long>("anchorbase.writes.refused", "{change}", "Changes refused: by a policy, a grant, a budget or a paused key.");
    public static readonly Counter<long> FunctionRuns = Meter.CreateCounter<long>("anchorbase.function.runs", "{run}", "Edge function runs, by trigger and outcome.");
    public static readonly Histogram<double> FunctionDuration = Meter.CreateHistogram<double>("anchorbase.function.duration", "ms", "How long edge function runs take.");
    public static readonly Histogram<double> WriteDuration = Meter.CreateHistogram<double>("anchorbase.write.duration", "ms", "How long a write to a project takes, lock to commit.");
    public static readonly Counter<long> RateLimited = Meter.CreateCounter<long>("anchorbase.rate_limited", "{request}", "Requests turned away by the per-key rate limit.");
    public static readonly Counter<long> AuditChecks = Meter.CreateCounter<long>("anchorbase.audit.checks", "{check}", "Scheduled audit checks, by result.");

    public static bool Enabled(IConfiguration config) =>
        !string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"]) || config.GetValue<bool>("Anchorbase:Telemetry:Enabled");

    public static void AddAnchorbaseTelemetry(this WebApplicationBuilder builder)
    {
        if (!Enabled(builder.Configuration)) return;
        var region = builder.Configuration["Anchorbase:Region"] ?? "local";
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(builder.Configuration["OTEL_SERVICE_NAME"] ?? "anchorbase", serviceVersion: Version)
                .AddAttributes([new("anchorbase.region", region)]))
            .WithTracing(t => t
                .AddSource(Name, "Npgsql")
                .AddAspNetCoreInstrumentation(o => o.Filter = http => !http.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation()
                .AddOtlpExporter())
            .WithMetrics(m => m
                .AddMeter(Name, "Npgsql")
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter());
        builder.Logging.AddOpenTelemetry(o =>
        {
            o.IncludeFormattedMessage = true;
            o.IncludeScopes = true;
            o.AddOtlpExporter();
        });
    }

    // ---------------------------------------------------------------- Health

    /// <summary>
    /// /health: the process is up (for liveness probes; nothing else is checked). /health/ready: it can serve, meaning the
    /// region's database, the control database and file storage all answer (for readiness probes and load balancers).
    /// </summary>
    public static void AddAnchorbaseHealth(this IServiceCollection services) =>
        services.AddHealthChecks()
            .AddCheck<HomeDatabaseCheck>("database", tags: ["ready"])
            .AddCheck<ControlDatabaseCheck>("control", tags: ["ready"])
            .AddCheck<StorageCheck>("storage", tags: ["ready"]);

    public static void MapAnchorbaseHealth(this WebApplication app) =>
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = c => c.Tags.Contains("ready"),
            ResponseWriter = (http, report) => http.Response.WriteAsJsonAsync(new
            {
                status = report.Status.ToString().ToLowerInvariant(),
                checks = report.Entries.ToDictionary(e => e.Key, e => new
                {
                    status = e.Value.Status.ToString().ToLowerInvariant(),
                    ms = Math.Round(e.Value.Duration.TotalMilliseconds, 1),
                    error = e.Value.Exception?.Message ?? e.Value.Description,
                }),
            }),
        });

    private sealed class HomeDatabaseCheck(ProjectDatabases databases) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        {
            await using var db = databases.OpenHome();
            return await db.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Cannot reach the region's database.");
        }
    }

    private sealed class ControlDatabaseCheck(ControlDb control) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
            await control.Database.CanConnectAsync(ct) ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Cannot reach the control database.");
    }

    private sealed class StorageCheck(IBlobStore blobs) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        {
            _ = await blobs.ExistsAsync("health/probe", ct); // An answer either way means the store is there.
            return HealthCheckResult.Healthy();
        }
    }
}
