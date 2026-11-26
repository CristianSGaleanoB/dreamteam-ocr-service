using Microsoft.Extensions.Diagnostics.HealthChecks;
using OcrService.Infrastructure.Diagnostics;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public sealed class AzureProviderState : IHealthCheck
{
    private int ready;
    public void Observe(AzureCallResult result) => Interlocked.Exchange(ref ready,
        result.Disposition is AzureCallDisposition.Accepted or AzureCallDisposition.Pending or AzureCallDisposition.Succeeded or AzureCallDisposition.Downloaded ? 1 : 0);
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(Volatile.Read(ref ready) == 1 ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Azure execution is unverified or unavailable."));
}
