using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OcrService.Application.Configuration;
using OcrService.Application.Engines;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Diagnostics;
using OcrService.Infrastructure.Engines;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using OcrService.Infrastructure.Persistence;
using OcrService.Infrastructure.Artifacts;
using OcrService.Application.Artifacts;
using PaperlessAcl.Contracts;
using Microsoft.Extensions.Hosting;

namespace OcrService.Infrastructure.Providers;

public static class ProviderServices
{
    public static bool IsCloud(IConfiguration configuration) => configuration["Ocr:Provider"] == OcrProviderPolicy.AzureDocumentIntelligence;

    public static IServiceCollection AddCloudProvider(this IServiceCollection services, IConfiguration configuration)
    {
        var selected = configuration.GetSection("Ocr").Get<OcrProviderOptions>() ?? new();
        _ = new OcrProviderResolver(selected, []);
        if (!selected.AllowedProviders.Contains(selected.Provider, StringComparer.Ordinal))
            throw new InvalidOperationException("Selected OCR provider is not allowlisted.");
        if (!IsCloud(configuration)) return services;
        if (!selected.CloudEnabled || !selected.AllowedProviders.Contains(OcrProviderPolicy.AzureDocumentIntelligence, StringComparer.Ordinal))
            throw new InvalidOperationException("Azure OCR requires explicit cloud enablement and allowlisting.");
        services.AddOptions<DocumentProcessingOptions>().Bind(configuration.GetSection(DocumentProcessingOptions.SectionName))
            .Validate(o => o.IsRuntimeValid(), "Cloud document utilities or limits are invalid.").ValidateOnStart();
        services.AddOptions<AzureDocumentIntelligenceOptions>().Bind(configuration.GetSection(AzureDocumentIntelligenceOptions.SectionName))
            .Validate(o => o.IsValid(), "Azure OCR configuration is invalid.").ValidateOnStart();
        services.AddOptions<CloudExecutionOptions>().Bind(configuration.GetSection(CloudExecutionOptions.SectionName))
            .Validate(o => o.IsValid(), "Cloud execution budgets are invalid.")
            .Validate(o =>
            {
                var d = configuration.GetSection(DocumentProcessingOptions.SectionName).Get<DocumentProcessingOptions>();
                var storage = configuration.GetSection(CheckpointStorageOptions.SectionName).Get<CheckpointStorageOptions>();
                return d is not null && storage is not null && o.ReservationBytes <= storage.MaximumBytesPerExecution &&
                    o.ReservationBytes >= (long)d.MaximumInputBytes + d.MaximumPdfBytes + d.MaximumTextBytes + 2L*OcrProtocol.MaximumEventBytes &&
                    storage.MaximumPayloadBytes >= Math.Max(d.MaximumInputBytes, Math.Max(d.MaximumPdfBytes, Math.Max(d.MaximumTextBytes, OcrProtocol.MaximumEventBytes)));
            }, "Checkpoint reservations cannot retain the complete configured preparation/result envelope.").ValidateOnStart();
        services.AddOptions<CheckpointStorageOptions>().Bind(configuration.GetSection(CheckpointStorageOptions.SectionName))
            .Validate(o => o.IsValid(), "Checkpoint capacity and retention are required.").ValidateOnStart();
        services.AddSingleton(p => CloudManifest.Load(selected, p.GetRequiredService<IOptions<AzureDocumentIntelligenceOptions>>().Value,
            p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value, p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value));
        services.AddSingleton(p => p.GetRequiredService<CloudManifest>().Binding);
        services.AddSingleton(p => new OcrProviderResolver(selected, [p.GetRequiredService<ProviderExecutionBinding>().Policy]));
        services.AddSingleton(p => CanonicalCatalog.LoadEventContracts(p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value.ContractsRoot));
        services.AddSingleton(p => G5Contracts.ForCloud(CanonicalCatalog.Verify(p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value.ContractsRoot),
            [new(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, selected.PolicyManifestSha256), selected.PolicyManifestSha256)]));
        services.AddSingleton<IProviderExecutionStore>(p => new PostgresProviderExecutionStore(p.GetRequiredService<PostgresDatabase>(),
            p.GetRequiredService<OcrService.Application.Jobs.G5JobEventContracts>(),
            p.GetRequiredService<IProviderCheckpointCleanupVerifier>()));
        services.AddSingleton<IProviderCheckpointCleanupVerifier>(p => new CloudCheckpointCleanupVerifier(
            p.GetRequiredService<IOptions<ArtifactStorageOptions>>().Value,
            p.GetRequiredService<G5Contracts>(), p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value));
        services.AddSingleton(p => new CloudDocumentTools(p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value));
        services.AddSingleton(p => new CloudDocumentPreparation(p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value));
        foreach (var auxiliary in new[] { "tika", "gotenberg" })
            services.AddHttpClient("cloud-" + auxiliary, (p, client) =>
            {
                var options = p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value;
                client.BaseAddress = new Uri((auxiliary == "tika" ? options.TikaEndpoint : options.GotenbergEndpoint).TrimEnd('/') + "/");
                client.Timeout = Timeout.InfiniteTimeSpan;
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        services.AddSingleton(p => new DocumentDependencies(p.GetRequiredService<IHttpClientFactory>().CreateClient("cloud-tika"),
            p.GetRequiredService<IHttpClientFactory>().CreateClient("cloud-gotenberg")));
        services.AddSingleton(p => new CloudPdfArtifacts(p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value,
            p.GetRequiredService<CloudDocumentTools>(), p.GetRequiredService<DocumentDependencies>()));
        services.AddSingleton<AzureProviderState>();
        services.AddSingleton<ICloudRequestGate>(p => new CloudRequestGate(p.GetRequiredService<PostgresDatabase>(),
            p.GetRequiredService<IOptions<AzureDocumentIntelligenceOptions>>().Value, p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value));
        services.AddHealthChecks().AddCheck<AzureProviderState>("azure-provider", tags: [ReadinessChecks.Tag]);
        services.AddSingleton(p => AzureDocumentClient.CreateAsync(p.GetRequiredService<IOptions<AzureDocumentIntelligenceOptions>>().Value).GetAwaiter().GetResult());
        services.AddSingleton(p => new CloudDocumentExecution(p.GetRequiredService<IProviderExecutionStore>(), p.GetRequiredService<AzureDocumentClient>(),
            new AzureResultMapper(p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.MaximumJsonBytes,
                p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value.MaximumTextBytes),
            new(p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value.MaximumInputBytes,
                p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.MaximumJsonBytes,
                p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value.MaximumPdfBytes),
            new(TimeSpan.FromSeconds(p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.PollIntervalSeconds),
                TimeSpan.FromSeconds(p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.InitialBackoffSeconds),
                TimeSpan.FromSeconds(p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value.MaximumBackoffSeconds)), p.GetRequiredService<AzureProviderState>(),
            p.GetRequiredService<ICloudRequestGate>()));
        services.AddSingleton<IProviderExecution>(p => new AzureProviderExecution(p.GetRequiredService<IProviderExecutionStore>(),
            p.GetRequiredService<CloudDocumentExecution>(), p.GetRequiredService<CloudDocumentPreparation>(), p.GetRequiredService<CloudDocumentTools>(),
            p.GetRequiredService<DocumentDependencies>(), p.GetRequiredService<CloudPdfArtifacts>(), p.GetRequiredService<ProviderExecutionBinding>(),
            p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value, p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value));
        services.AddHostedService<CloudConfigurationCheck>();
        return services;
    }

    private sealed class CloudConfigurationCheck(CloudManifest manifest, AzureDocumentClient client) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = manifest.Binding;
            _ = client.Client;
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
