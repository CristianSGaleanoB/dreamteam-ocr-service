using Microsoft.Extensions.Diagnostics.HealthChecks;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Messaging;
using OcrService.Infrastructure.Persistence;

namespace OcrService.Infrastructure.Diagnostics;

/// <summary>Identifies dependency probes selected by the host readiness endpoint.</summary>
public static class ReadinessChecks
{
    /// <summary>Tag selecting dependency probes for the anonymous readiness endpoint.</summary>
    public const string Tag = "ready";
}

/// <summary>Reports only up/down; the failure kind and provider detail are not exposed.</summary>
/// <param name="database">Service-owned PostgreSQL connection and transaction boundary.</param>
public sealed class DatabaseReadinessCheck(PostgresDatabase database) : IHealthCheck
{
    /// <summary>Performs the non-mutating service database probe and converts safe storage failure to unhealthy.</summary>
    /// <param name="context">Health-check execution context.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding dependency availability only, without credentials, paths, recognized content or result references.</returns>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await database.PingAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (OcrStorageException) { return HealthCheckResult.Unhealthy(); }
    }
}

/// <summary>Uses the authenticated TLS connection state only; no stream command is issued, so the
/// probe needs no grant beyond the worker role's existing connection.</summary>
/// <param name="connection">Shared configured Valkey connection owner.</param>
public sealed class BrokerReadinessCheck(ValkeyConnection connection) : IHealthCheck
{
    /// <summary>Reports authenticated broker connection availability without issuing a Streams command.</summary>
    /// <param name="context">Health-check execution context.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding dependency availability only, without credentials, paths, recognized content or result references.</returns>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var multiplexer = await connection.GetAsync(cancellationToken);
            return multiplexer.IsConnected ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy();
        }
        catch (OcrTransportException) { return HealthCheckResult.Unhealthy(); }
    }
}
