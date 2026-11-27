using System.Text.Json;
using System.Text.Json.Nodes;

using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Persistence;

using PaperlessAcl.Contracts;

namespace OcrService.EventContract.Tests;

public sealed class JobProviderIdentityTests
{
    private static string Catalog => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../contracts/catalog"));

    [Theory]
    [InlineData(2, OcrProviderPolicy.Local)]
    [InlineData(3, OcrProviderPolicy.Local)]
    [InlineData(4, OcrProviderPolicy.Local)]
    [InlineData(5, OcrProviderPolicy.Local)]
    [InlineData(6, OcrProviderPolicy.AzureDocumentIntelligence)]
    public void ValidatedRequestAndOutcomeExposeProviderWithoutChangingFingerprints(int version, string provider)
    {
        using var vector = JsonDocument.Parse(File.ReadAllText(Path.Combine(Catalog, $"vectors/g5.v{version}.json")));
        var value = vector.RootElement;
        string Read(string id, string property) => version == 2
            ? value.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id).GetProperty("raw").GetString()!
            : value.GetProperty(property).GetRawText();
        var request = Read("valid-request", "request");
        using var body = JsonDocument.Parse(request);
        var reader = new OcrJobEventContracts(new(Catalog, value.GetProperty("engine_digest").GetString()!,
            value.TryGetProperty("multiformat_engine_digest", out var multi) ? multi.GetString() : null,
            version == 6 ? [new(new(provider, 1, value.GetProperty("policy_manifest_digest").GetString()!),
                body.RootElement.GetProperty("snapshot").GetProperty("engine_manifest").GetProperty("digest").GetString()!)] : null));
        var identity = reader.ReadRequest(request);
        Assert.Equal(provider, identity.Provider);
        Assert.Equal(body.RootElement.GetProperty("correlation_id").GetString(), identity.CorrelationId);
        Assert.Equal(JsonCanonicalization.Digest(request), identity.Fingerprint);
        Assert.Equal(identity, reader.ReadRequest(JsonNode.Parse(request)!.ToJsonString(new() { WriteIndented = true })));
        if (version == 2 || value.TryGetProperty("completed", out _))
        {
            var outcome = Read("valid-completed", "completed");
            Assert.Equal(provider, reader.ReadOutcome(outcome).Provider);
            reader.ValidateBinding(request, outcome);
        }
    }

    [Fact]
    public void ProviderProjectionMigrationIsEmbeddedInDeploymentAssembly()
    {
        var resources = typeof(PostgresMigrations).Assembly.GetManifestResourceNames();
        Assert.Equal(new[] { "001_jobs_outbox.sql", "002_provider_execution.sql", "003_provider_rate.sql", "004_job_providers.sql", "005_azure_configuration.sql" },
            resources.Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
                .Select(n => n[(n.LastIndexOf("Migrations.", StringComparison.Ordinal) + "Migrations.".Length)..]));
    }
}
