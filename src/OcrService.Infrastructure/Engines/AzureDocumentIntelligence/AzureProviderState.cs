using Microsoft.Extensions.Diagnostics.HealthChecks;
using OcrService.Infrastructure.Diagnostics;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Exposes readiness based on the last observed Azure call without making health-check requests.</summary>
public sealed class AzureProviderState : IHealthCheck
{
    /// <summary>Atomic last-call readiness flag; initial state remains unverified.</summary>
    private int ready;
    /// <summary>Updates readiness from the observed call disposition using an atomic exchange.</summary>
    /// <param name="result">Observed HTTP acceptance/status knowledge, response bytes and retry timing.</param>
    public void Observe(AzureCallResult result) => Interlocked.Exchange(ref ready,
        result.Disposition is AzureCallDisposition.Accepted or AzureCallDisposition.Pending or AzureCallDisposition.Succeeded or AzureCallDisposition.Downloaded ? 1 : 0);
    /// <summary>Reports healthy only after an accepted, pending, succeeded or downloaded observation.</summary>
    /// <param name="context">Health-check execution context.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding dependency availability only, without credentials, paths, recognized content or result references.</returns>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Volatile.Read(ref ready) == 1 ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Azure execution is unverified or unavailable."));
}
