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

public static class ArtifactServices
{
    /// <summary>Explicit opt-in (<c>Artifacts:Enabled</c>). Nothing is registered by default.</summary>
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
                    provider.GetRequiredService<G5Contracts>(), documentOptions: provider.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value);
            var engine = provider.GetRequiredService<IOptions<EngineOptions>>().Value;
            var contracts = new G5Contracts(CanonicalCatalog.Verify(engine.ContractsRoot), engine.ManifestSha256);
            return new FileSystemArtifactStore(provider.GetRequiredService<IOptions<ArtifactStorageOptions>>().Value, contracts, engine);
        });
        services.AddHealthChecks().AddCheck<ArtifactStorageReadinessCheck>("artifacts", tags: [ReadinessChecks.Tag]);
        return services;
    }
}

/// <summary>Up/down only: the volume root is present and listable. Never reports paths or contents.</summary>
public sealed class ArtifactStorageReadinessCheck(IOptions<ArtifactStorageOptions> options) : IHealthCheck
{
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
