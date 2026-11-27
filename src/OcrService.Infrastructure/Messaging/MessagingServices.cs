using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OcrService.Application;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Diagnostics;
using OcrService.Infrastructure.Contracts;
using OcrService.Infrastructure.Persistence;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;
using OcrService.Infrastructure.Providers;
using OcrService.Application.Providers;

namespace OcrService.Infrastructure.Messaging;

/// <summary>Composes optional durable request consumption, trust, artifacts and outbox publication.</summary>
public static class MessagingServices
{
    /// <summary>Opt-in processing composition. No broker or database is registered by default.</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>The same service collection with the enabled capability registrations.</returns>
    public static IServiceCollection AddOcrMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        var processingEnabled = configuration.GetValue<bool>("G5:Enabled");
        var cloud = ProviderServices.CloudAvailable(configuration);
        if (configuration.GetValue<bool>("Broker:Enabled") &&
            (cloud || Enum.TryParse<OcrExecutionProfile>(configuration["Engine:Profile"], true, out var profile) &&
            profile == OcrExecutionProfile.General))
        {
            if (!processingEnabled || configuration.GetValue<bool>("Database:AllowUnencryptedIsolatedDatabase"))
                throw new InvalidOperationException("General processing requires G5 and verified database TLS.");
        }
        services.AddOptions<OcrAdmissionOptions>().Bind(configuration.GetSection("G5"))
            .Validate(o => o.IsValid(), "Authoritative processing requires G5 activation.").ValidateOnStart();
        if (processingEnabled && (!configuration.GetValue<bool>("Broker:Enabled") || !configuration.GetValue<bool>("Trust:Enabled") ||
            !configuration.GetValue<bool>("Artifacts:Enabled")))
            throw new InvalidOperationException("G5 requires explicit broker, G3 trust and I4 artifact activation.");
        if (!configuration.GetValue<bool>("Broker:Enabled")) return services;
        services.AddOptions<BrokerOptions>().Bind(configuration.GetSection("Broker"))
            .Validate(o => o.IsValid() && File.Exists(o.PasswordFile) && File.Exists(o.CertificateAuthorityFile),
                "Invalid OCR broker configuration.").ValidateOnStart();
        services.AddOptions<DeliveryOptions>().Bind(configuration.GetSection("Delivery"))
            .Validate(o => o.IsValid(), "Explicit bounded delivery policies are required.")
            .Validate(o => o.LeaseRenewalMilliseconds < configuration.GetValue("Database:LeaseDurationSeconds", 60) * 1000L / 2 &&
                o.MaximumPendingOutcomes <= configuration.GetValue("Database:MaximumOutboxBatch", 100),
                "Lease renewal and outbox bounds do not match database configuration.").ValidateOnStart();
        services.AddOcrPersistence(configuration);
        services.AddSingleton(provider => new ValkeyConnection(provider.GetRequiredService<IOptions<BrokerOptions>>().Value));
        services.AddHealthChecks().AddCheck<BrokerReadinessCheck>("broker", tags: [ReadinessChecks.Tag]);
        var trusted = configuration.GetValue<bool>("Trust:Enabled");
        if (trusted) AddTrust(services, configuration);
        services.AddSingleton<IEventStreams>(provider => new ValkeyEventStreams(provider.GetRequiredService<ValkeyConnection>(),
            provider.GetRequiredService<IOptions<BrokerOptions>>().Value, trusted ? provider.GetRequiredService<EventSigner>() : null));
        if (processingEnabled)
        {
            services.TryAddSingleton(provider =>
            {
                var engine = provider.GetRequiredService<IOptions<EngineOptions>>().Value;
                return new OcrEventContracts(CanonicalCatalog.Verify(engine.ContractsRoot), engine.ManifestSha256,
                    engine.MultiformatEnabled ? engine.MultiformatManifestSha256 : null);
            });
            services.AddSingleton(provider =>
            {
                var engine = provider.GetRequiredService<IOptions<EngineOptions>>().Value;
                var options = OcrProviderConfiguration.Bind(configuration);
                List<OcrProviderPolicy> policies = [new(OcrProviderPolicy.Local, 1, engine.ManifestSha256, engine.ManifestSha256)];
                if (engine.MultiformatEnabled && engine.MultiformatManifestSha256 != engine.ManifestSha256)
                    policies.Add(new(OcrProviderPolicy.Local, 1, engine.MultiformatManifestSha256, engine.MultiformatManifestSha256));
                if (cloud && !ProviderServices.RuntimeEnabled(configuration)) policies.Add(provider.GetRequiredService<ProviderExecutionBinding>().Policy);
                return new OcrProviderResolver(options, policies)
                {
                    TrustedRuntimePolicy = ProviderServices.RuntimeEnabled(configuration)
                        ? provider.GetRequiredService<RuntimeAzureConfiguration>().Resolve : null
                };
            });
            services.AddSingleton<OcrJobEventContracts>();
            services.AddSingleton<IJobStore>(provider => new PostgresJobStore(provider.GetRequiredService<PostgresDatabase>(),
                provider.GetRequiredService<OcrJobEventContracts>()) { RuntimeCloudAdministration = ProviderServices.RuntimeEnabled(configuration) });
            services.AddSingleton(provider => new OcrJobProcessor(provider.GetRequiredService<OcrEventContracts>(),
                provider.GetRequiredService<OcrService.Application.Artifacts.IArtifactStore>(),
                provider.GetRequiredService<OcrService.Application.Engines.IOcrProcessor>(),
                provider.GetRequiredService<IOptions<EngineOptions>>().Value,
                cloud ? provider.GetRequiredService<IProviderExecution>() : null));
            services.AddSingleton(provider => new OcrJobExecutor(provider.GetRequiredService<IJobStore>(),
                provider.GetRequiredService<OcrJobEventContracts>(), provider.GetRequiredService<OcrJobProcessor>(),
                provider.GetRequiredService<OcrService.Application.Artifacts.IArtifactStore>(),
                provider.GetRequiredService<IOptions<DeliveryOptions>>().Value,
                cloud ? provider.GetRequiredService<IProviderExecutionStore>() : null));
            services.AddSingleton(provider => new OcrRequestWorker(provider.GetRequiredService<IEventStreams>(),
                provider.GetRequiredService<IJobStore>(), provider.GetRequiredService<IOutbox>(),
                provider.GetRequiredService<OcrJobEventContracts>(), provider.GetRequiredService<OcrJobExecutor>(),
                provider.GetRequiredService<EventVerifier>(), provider.GetRequiredService<IOptions<BrokerOptions>>().Value,
                provider.GetRequiredService<IOptions<DeliveryOptions>>().Value, provider.GetRequiredService<ILogger<OcrRequestWorker>>(),
                provider.GetRequiredService<IOptions<OcrAdmissionOptions>>().Value,
                provider.GetRequiredService<IOptions<EngineOptions>>().Value,
                cloud ? provider.GetRequiredService<IProviderExecutionStore>() : null, cloud,
                provider.GetRequiredService<OcrProviderResolver>()));
            services.AddSingleton(provider => new OcrOutboxPublisher(provider.GetRequiredService<IEventStreams>(),
                provider.GetRequiredService<IOutbox>(), provider.GetRequiredService<EventContracts>(),
                provider.GetRequiredService<IOptions<DeliveryOptions>>().Value, provider.GetRequiredService<ILogger<OcrOutboxPublisher>>(),
                provider.GetRequiredService<OcrJobEventContracts>()));
            services.AddHostedService(provider => provider.GetRequiredService<OcrRequestWorker>());
            services.AddHostedService(provider => provider.GetRequiredService<OcrOutboxPublisher>());
            return services;
        }
        services.AddSingleton<ISyntheticJobProcessor>(provider => new TransportTestProcessor(provider.GetRequiredService<EventContracts>(), true));
        services.AddSingleton(provider => new SyntheticOcrRequestWorker(provider.GetRequiredService<IEventStreams>(), provider.GetRequiredService<IJobStore>(),
            provider.GetRequiredService<IOutbox>(), provider.GetRequiredService<ISyntheticJobProcessor>(), provider.GetRequiredService<EventContracts>(),
            provider.GetRequiredService<IOptions<BrokerOptions>>().Value, provider.GetRequiredService<IOptions<DeliveryOptions>>().Value,
            provider.GetRequiredService<ILogger<SyntheticOcrRequestWorker>>(), trusted ? provider.GetRequiredService<EventVerifier>() : null));
        services.AddSingleton(provider => new OcrOutboxPublisher(provider.GetRequiredService<IEventStreams>(), provider.GetRequiredService<IOutbox>(),
            provider.GetRequiredService<EventContracts>(), provider.GetRequiredService<IOptions<DeliveryOptions>>().Value,
            provider.GetRequiredService<ILogger<OcrOutboxPublisher>>()));
        services.AddHostedService(provider => provider.GetRequiredService<SyntheticOcrRequestWorker>());
        services.AddHostedService(provider => provider.GetRequiredService<OcrOutboxPublisher>());
        return services;
    }

    /// <summary>G3 trust material is validated at startup; any failure stops the host (fail closed).</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    private static void AddTrust(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<TrustOptions>().Bind(configuration.GetSection("Trust"))
            .Validate(o =>
            {
                if (!o.IsValid()) return false;
                try
                {
                    TrustKeyRegistry.Load(o.RegistryPath, o.RegistrySha256);
                    _ = new EventSigner(o.SigningKeyPath, o.KeyId, TrustParties.Service, o.Environment);
                    return true;
                }
                catch (Exception error) when (error is TrustException or IOException or UnauthorizedAccessException) { return false; }
            }, "Invalid G3 trust configuration.").ValidateOnStart();
        services.AddSingleton(provider =>
        {
            var o = provider.GetRequiredService<IOptions<TrustOptions>>().Value;
            return new EventSigner(o.SigningKeyPath, o.KeyId, TrustParties.Service, o.Environment);
        });
        services.AddSingleton(provider =>
        {
            var o = provider.GetRequiredService<IOptions<TrustOptions>>().Value;
            return new EventVerifier(TrustKeyRegistry.Load(o.RegistryPath, o.RegistrySha256), o.Environment, TrustParties.Service);
        });
    }
}
