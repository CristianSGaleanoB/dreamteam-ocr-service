using System.Text.Json;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using OcrService.Infrastructure.Engines;
using OcrService.Infrastructure.Engines.AzureDocumentIntelligence;
using OcrService.Infrastructure.Persistence;

namespace OcrService.Infrastructure.Providers;

/// <summary>Resolves the immutable version from the admitted request, never from current defaults.</summary>
public sealed class RuntimeAzureExecution(RuntimeAzureConfiguration configuration, IJobStore jobs,
    IProviderExecutionStore store, PostgresDatabase database, AzureProviderState state,
    CloudDocumentPreparation preparation, CloudDocumentTools tools, DocumentDependencies dependencies,
    CloudPdfArtifacts artifacts) : IProviderExecution
{
    public async Task<OcrResult> AdvanceAsync(ExecutionLease lease, OcrInput input, OcrOptions requested, CancellationToken ct)
    {
        var job = await jobs.ReadAsync(lease.Job, ct) ?? throw new InvalidDataException("Retained cloud job unavailable.");
        using var request = JsonDocument.Parse(job.RequestBody);
        var digest = request.RootElement.GetProperty("snapshot").GetProperty("execution_policy").GetProperty("manifest_digest").GetString()!;
        var version = await configuration.FindAsync(digest, ct) ?? throw new InvalidDataException("Retained cloud configuration unavailable.");
        var binding = RuntimeAzureConfiguration.Verify(version, digest).Binding;
        using var client = AzureDocumentClient.CreateWithKey(version.Azure, version.Key);
        var options = version.Execution;
        var documents = version.Documents;
        var execution = new CloudDocumentExecution(store, client,
            new AzureResultMapper(options.MaximumJsonBytes, documents.MaximumTextBytes),
            new(documents.MaximumInputBytes, options.MaximumJsonBytes, documents.MaximumPdfBytes),
            new(TimeSpan.FromSeconds(options.PollIntervalSeconds), TimeSpan.FromSeconds(options.InitialBackoffSeconds),
                TimeSpan.FromSeconds(options.MaximumBackoffSeconds)), state,
            new CloudRequestGate(database, version.Azure, options));
        var selected = new AzureProviderExecution(store, execution, preparation, tools, dependencies, artifacts, binding, options, documents);
        return await selected.AdvanceAsync(lease, input, requested, ct);
    }
}
