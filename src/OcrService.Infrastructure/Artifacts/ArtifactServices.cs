using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Diagnostics;
using PaperlessAcl.Contracts;
using OcrService.Infrastructure.Providers;

namespace OcrService.Infrastructure.Artifacts;

/// <summary>Registers the explicitly enabled artifact adapter and payload-free readiness probe.</summary>
public static class ArtifactServices
{
    /// <summary>Explicit opt-in (<c>Artifacts:Enabled</c>). Nothing is registered by default.</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>The same service collection with the enabled capability registrations.</returns>
    public static IServiceCollection AddOcrArtifacts(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Artifacts:Enabled")) return services;
        services.AddOptions<ArtifactStorageOptions>().Bind(configuration.GetSection("Artifacts"))
            .Validate(o => o.IsValid(), "Artifact storage root must be an existing absolute non-root directory.")
            .ValidateOnStart();
        services.AddSingleton<IArtifactStore>(provider =>
        {
            if (ProviderServices.IsCloud(configuration))
                return new FileSystemArtifactStore(provider.GetRequiredService<IOptions<ArtifactStorageOptions>>().Value,
                    provider.GetRequiredService<OcrEventContracts>(), documentOptions: provider.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value);
            var engine = provider.GetRequiredService<IOptions<EngineOptions>>().Value;
            var contracts = new OcrEventContracts(CanonicalCatalog.Verify(engine.ContractsRoot), engine.ManifestSha256);
            return new FileSystemArtifactStore(provider.GetRequiredService<IOptions<ArtifactStorageOptions>>().Value, contracts, engine);
        });
        services.AddHealthChecks().AddCheck<ArtifactStorageReadinessCheck>("artifacts", tags: [ReadinessChecks.Tag]);
        return services;
    }
}

/// <summary>Up/down only: the volume root is present and listable. Never reports paths or contents.</summary>
/// <param name="options">Shared artifact root and filesystem access limits.</param>
public sealed class ArtifactStorageReadinessCheck(IOptions<ArtifactStorageOptions> options) : IHealthCheck
{
    /// <summary>Reports whether the configured volume root is listable without returning any path or content.</summary>
    /// <param name="context">Health-check execution context.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding dependency availability only, without credentials, paths, recognized content or result references.</returns>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(options.Value.Root).GetEnumerator();
            entries.MoveNext();
            return Task.FromResult(HealthCheckResult.Healthy());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy());
        }
    }
}
