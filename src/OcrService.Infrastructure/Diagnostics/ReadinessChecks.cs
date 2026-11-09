using Microsoft.Extensions.Diagnostics.HealthChecks;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Messaging;
using OcrService.Infrastructure.Persistence;

namespace OcrService.Infrastructure.Diagnostics;

public static class ReadinessChecks
{
    /// <summary>Tag selecting dependency probes for the anonymous readiness endpoint.</summary>
    public const string Tag = "ready";
}

/// <summary>Reports only up/down; the failure kind and provider detail are not exposed.</summary>
public sealed class DatabaseReadinessCheck(PostgresDatabase database) : IHealthCheck
{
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
public sealed class BrokerReadinessCheck(ValkeyConnection connection) : IHealthCheck
{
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
