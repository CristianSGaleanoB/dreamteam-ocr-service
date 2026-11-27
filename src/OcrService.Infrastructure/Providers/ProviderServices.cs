using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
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
using Microsoft.AspNetCore.DataProtection;

namespace OcrService.Infrastructure.Providers;

/// <summary>Registers optional cloud processing alongside Local using validated measured policy and finite budgets.</summary>
public static class ProviderServices
{
    /// <summary>Reports the administrative deployment default; it does not decide each accepted request's provider.</summary>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>True when Azure is the administrative deployment default.</returns>
    public static bool IsCloud(IConfiguration configuration) => configuration["Ocr:Provider"] == OcrProviderPolicy.AzureDocumentIntelligence;

    /// <summary>Reports whether optional cloud capability is enabled in configuration.</summary>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>True when optional cloud capability is enabled.</returns>
    public static bool RuntimeEnabled(IConfiguration configuration) => configuration.GetValue<bool>("AzureAdministration:Enabled");

    public static bool CloudAvailable(IConfiguration configuration) => RuntimeEnabled(configuration) || configuration.GetValue<bool>("Ocr:CloudEnabled");

    /// <summary>Validates provider allowlisting and composes cloud preparation, checkpoints, client, pacing and startup checks only when enabled.</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>The same service collection with the enabled capability registrations.</returns>
    public static IServiceCollection AddCloudProvider(this IServiceCollection services, IConfiguration configuration)
    {
        var runtime = RuntimeEnabled(configuration);
        var selected = OcrProviderConfiguration.Bind(configuration);
        _ = new OcrProviderResolver(selected, []);
        if (!selected.AllowedProviders.Contains(selected.Provider, StringComparer.Ordinal))
            throw new InvalidOperationException("Selected OCR provider is not allowlisted.");
        if (!CloudAvailable(configuration))
        {
            if (IsCloud(configuration)) throw new InvalidOperationException("Selected Azure provider is unavailable.");
            return services;
        }
        if (!runtime && (!selected.CloudEnabled || !selected.AllowedProviders.Contains(OcrProviderPolicy.AzureDocumentIntelligence, StringComparer.Ordinal)))
            throw new InvalidOperationException("Azure OCR requires explicit cloud enablement and allowlisting.");
        services.AddOptions<DocumentProcessingOptions>().Bind(configuration.GetSection(DocumentProcessingOptions.SectionName))
            .Validate(o => o.IsRuntimeValid(), "Cloud document utilities or limits are invalid.").ValidateOnStart();
        services.AddOptions<AzureDocumentIntelligenceOptions>().Bind(configuration.GetSection(AzureDocumentIntelligenceOptions.SectionName))
            .Validate(o => runtime ? o.ModelId == "prebuilt-read" && o.ApiVersion == "2024-11-30" &&
                o.SubmissionTimeoutSeconds > 0 && o.RequestTimeoutSeconds > 0 && o.MaximumExecutionSeconds > 0 : o.IsValid(),
                "Azure OCR configuration is invalid.").ValidateOnStart();
        services.AddOptions<CloudExecutionOptions>().Bind(configuration.GetSection(CloudExecutionOptions.SectionName))
            .Validate(o => o.IsValid(), "Cloud execution budgets are invalid.")
            .Validate<IOptions<DocumentProcessingOptions>, IOptions<CheckpointStorageOptions>>((o, documents, checkpoints) =>
            {
                var d = documents.Value;
                var storage = checkpoints.Value;
                return o.ReservationBytes <= storage.MaximumBytesPerExecution &&
                    o.ReservationBytes >= (long)d.MaximumInputBytes + d.MaximumPdfBytes + d.MaximumTextBytes + 2L*OcrProtocol.MaximumEventBytes &&
                    storage.MaximumPayloadBytes >= Math.Max(d.MaximumInputBytes, Math.Max(d.MaximumPdfBytes, Math.Max(d.MaximumTextBytes, OcrProtocol.MaximumEventBytes)));
            }, "Checkpoint reservations cannot retain the complete configured preparation/result envelope.").ValidateOnStart();
        services.AddCheckpointStorageOptions(configuration);
        if (!runtime)
        {
            services.AddSingleton(p => CloudManifest.Load(selected, p.GetRequiredService<IOptions<AzureDocumentIntelligenceOptions>>().Value,
                p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value, p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value));
            services.AddSingleton(p => p.GetRequiredService<CloudManifest>().Binding);
            services.AddSingleton(p =>
            {
                var engine = p.GetRequiredService<IOptions<EngineOptions>>().Value;
                return new OcrEventContracts(CanonicalCatalog.Verify(engine.ContractsRoot), engine.ManifestSha256,
                    engine.MultiformatEnabled ? engine.MultiformatManifestSha256 : null,
                    [new(new(OcrProviderPolicy.AzureDocumentIntelligence, 1, selected.PolicyManifestSha256), selected.PolicyManifestSha256)]);
            });
        }
        else
        {
            var keyRoot = configuration["AzureAdministration:KeyRingPath"] ?? throw new InvalidOperationException("Persistent Azure key storage is required.");
            if (!Path.IsPathFullyQualified(keyRoot) || OperatingSystem.IsWindows()) throw new InvalidOperationException("Invalid Azure key storage.");
            var directory = new DirectoryInfo(keyRoot);
            if (!directory.Exists || directory.LinkTarget is not null ||
                (File.GetUnixFileMode(keyRoot) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)) != 0)
                throw new InvalidOperationException("Azure key storage must be a private persistent directory.");
            services.AddDataProtection().SetApplicationName("sd6-ocr-azure").PersistKeysToFileSystem(directory);
            services.AddSingleton<RuntimeAzureConfiguration>();
            services.AddSingleton<IAzureConfigurationAdministration>(p => p.GetRequiredService<RuntimeAzureConfiguration>());
            services.AddHostedService<RetainedAzureConfigurationImport>();
            services.AddHostedService<AzureCredentialRetention>();
            services.AddSingleton(p =>
            {
                var engine = p.GetRequiredService<IOptions<EngineOptions>>().Value;
                return new OcrEventContracts(CanonicalCatalog.Verify(engine.ContractsRoot), engine.ManifestSha256,
                    engine.MultiformatEnabled ? engine.MultiformatManifestSha256 : null)
                    { TrustedCloudPolicy = p.GetRequiredService<RuntimeAzureConfiguration>().Binding };
            });
        }
        services.AddSingleton<IProviderExecutionStore>(p => new PostgresProviderExecutionStore(p.GetRequiredService<PostgresDatabase>(),
            p.GetRequiredService<OcrService.Application.Jobs.OcrJobEventContracts>(),
            p.GetRequiredService<IProviderCheckpointCleanupVerifier>()));
        services.AddSingleton<IProviderCheckpointCleanupVerifier>(p => new CloudCheckpointCleanupVerifier(
            p.GetRequiredService<IOptions<ArtifactStorageOptions>>().Value,
            p.GetRequiredService<OcrEventContracts>(), p.GetRequiredService<IOptions<DocumentProcessingOptions>>().Value));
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
        if (!runtime)
        {
            services.AddSingleton<ICloudRequestGate>(p => new CloudRequestGate(p.GetRequiredService<PostgresDatabase>(),
                p.GetRequiredService<IOptions<AzureDocumentIntelligenceOptions>>().Value, p.GetRequiredService<IOptions<CloudExecutionOptions>>().Value));
            if (IsCloud(configuration))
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
        }
        else services.AddSingleton<IProviderExecution, RuntimeAzureExecution>();
        return services;
    }

    /// <summary>Seals retained deployment credentials without replacing files or granting new Cloud admission.</summary>
    private sealed class RetainedAzureConfigurationImport(RuntimeAzureConfiguration store, IConfiguration configuration) : IHostedService
    {
        public async Task StartAsync(CancellationToken ct)
        {
            var policy = OcrProviderConfiguration.Bind(configuration);
            if (string.IsNullOrEmpty(policy.PolicyManifestSha256)) return;
            var azure = configuration.GetSection(AzureDocumentIntelligenceOptions.SectionName).Get<AzureDocumentIntelligenceOptions>() ?? new();
            var documents = configuration.GetSection(DocumentProcessingOptions.SectionName).Get<DocumentProcessingOptions>() ?? new();
            var execution = configuration.GetSection(CloudExecutionOptions.SectionName).Get<CloudExecutionOptions>() ?? new();
            await store.ImportLegacyAsync(policy, azure, documents, execution, ct);
        }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class AzureCredentialRetention(RuntimeAzureConfiguration store,
        Microsoft.Extensions.Logging.ILogger<AzureCredentialRetention> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { await store.RetireUnusedCredentialsAsync(ct); }
                catch (Exception error) when (error is OcrService.Application.Jobs.OcrStorageException or
                    InvalidDataException or System.Security.Cryptography.CryptographicException)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                        "Azure credential retention deferred; encrypted state preserved.");
                }
            }
        }
    }

    private sealed class CloudConfigurationCheck(CloudManifest manifest, AzureDocumentClient client) : IHostedService
    {
        /// <summary>Forces manifest/client initialization without issuing a recognition request.</summary>
        /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = manifest.Binding;
            _ = client.Client;
            return Task.CompletedTask;
        }
        /// <summary>Completes shutdown without additional provider calls or state changes.</summary>
        /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
