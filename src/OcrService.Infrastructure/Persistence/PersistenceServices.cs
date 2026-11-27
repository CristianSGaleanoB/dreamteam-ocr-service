using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Infrastructure.Diagnostics;
using OcrService.Infrastructure.Providers;

namespace OcrService.Infrastructure.Persistence;

/// <summary>Registers optional service-owned persistence and non-mutating diagnostic queries.</summary>
public static class PersistenceServices
{
    /// <summary>Binds the same defaulted, validated checkpoint capacity for runtime and explicit migration.</summary>
    public static IServiceCollection AddCheckpointStorageOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CheckpointStorageOptions>().Bind(configuration.GetSection(CheckpointStorageOptions.SectionName))
            .Validate(o => o.IsValid(), "Checkpoint capacity and retention are required.").ValidateOnStart();
        return services;
    }

    /// <summary>Opt-in composition only: registered by isolated messaging or enabled diagnostics, never by default.</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>The same service collection with the enabled capability registrations.</returns>
    public static IServiceCollection AddOcrPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOcrDatabaseOptions(configuration);
        services.AddSingleton(provider => new PostgresDatabase(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value,
            provider.GetRequiredService<ILogger<PostgresDatabase>>()));
        services.TryAddSingleton<IJobStore>(provider => new PostgresJobStore(provider.GetRequiredService<PostgresDatabase>(),
            provider.GetRequiredService<PaperlessAcl.Contracts.EventContracts>()));
        services.AddSingleton<IOutbox>(provider => new PostgresOutbox(provider.GetRequiredService<PostgresDatabase>()));
        services.AddSingleton<IJobStatusReader>(provider => new PostgresJobStatusReader(provider.GetRequiredService<PostgresDatabase>()));
        services.AddSingleton<JobStatusQuery>();
        services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database", tags: [ReadinessChecks.Tag]);
        return services;
    }

    /// <summary>Binds connection configuration and finite limits and rejects plaintext in General/cloud runtime selection.</summary>
    /// <param name="services">Existing dependency-injection collection to extend within the selected capability.</param>
    /// <param name="configuration">Host configuration read without changing deployment settings.</param>
    /// <returns>The same service collection with the enabled capability registrations.</returns>
    public static IServiceCollection AddOcrDatabaseOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>().Bind(configuration.GetSection("Database"))
            .PostConfigure(options => options.ConnectionString = configuration.GetConnectionString("OcrDb") ?? "")
            .Validate(PostgresDatabase.IsValid, "Invalid OCR database configuration.")
            .Validate(o => !ProviderServices.IsCloud(configuration) && (!Enum.TryParse<OcrExecutionProfile>(configuration["Engine:Profile"], true, out var profile) ||
                profile != OcrExecutionProfile.General) || !o.AllowUnencryptedIsolatedDatabase,
                "General processing requires PostgreSQL certificate and hostname verification.").ValidateOnStart();
        return services;
    }
}
