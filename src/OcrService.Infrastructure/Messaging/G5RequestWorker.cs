using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;
using OcrService.Application.Providers;

namespace OcrService.Infrastructure.Messaging;

/// <summary>Explicit G5 receipt-only lane. Request ACK follows terminal job/outbox commit;
/// recovery derives the same deadline from PostgreSQL admission time on every delivery.</summary>
public sealed class G5RequestWorker(IEventStreams streams, IJobStore jobs, IOutbox outbox,
    G5JobEventContracts contracts, G5JobExecution execution, EventVerifier trust,
    BrokerOptions broker, DeliveryOptions options, ILogger<G5RequestWorker> logger,
    G5AdmissionOptions? admissionOptions = null, EngineOptions? engineOptions = null,
    IProviderExecutionStore? providers = null, bool cloudComposition = false) : BackgroundService
{
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        if ((await outbox.ReadPendingAsync(options.MaximumPendingOutcomes, ct)).Count >= options.MaximumPendingOutcomes) return 0;
        if (providers is not null)
        {
            foreach (var key in await providers.ListDueAsync(options.MaximumConcurrency, ct))
            {
                var retained = await jobs.ReadAsync(key, ct);
                if (retained is not null) await ExecuteStoredAsync(retained, ct);
            }
            foreach (var key in await providers.ListCleanupCandidatesAsync(options.MaximumConcurrency, ct))
            {
                var saved = await providers.ReadAsync(key, ct);
                if (saved is null) continue;
                var eligible = await providers.MarkCleanupEligibleAsync(key, saved.Revision, ct);
                if (eligible.Disposition is ProviderWriteDisposition.Applied or ProviderWriteDisposition.Duplicate && eligible.Execution is { } executionState)
                    await providers.CleanupAsync(key, executionState.Revision, ct);
            }
        }
        var messages = await streams.ReadRequestsAsync(ct);
        await Parallel.ForEachAsync(messages, new ParallelOptions { CancellationToken = ct,
            MaxDegreeOfParallelism = options.MaximumConcurrency }, async (message, token) => await HandleAsync(message, token));
        return messages.Count;
    }

    public async Task<DeliveryDisposition> HandleAsync(StreamDelivery message, CancellationToken ct = default)
    {
        JobEventIdentity request;
        IReadOnlyDictionary<string, string> header;
        try
        {
            header = trust.Verify(message.Body, message.Trust, DateTimeOffset.UtcNow, TrustParties.Acl);
            request = contracts.ReadRequest(message.Body);
            using var parsed = JsonDocument.Parse(message.Body);
            if (G5Contracts.IsGeneralSchema(parsed.RootElement.GetProperty("schema_id").GetString()) !=
                (cloudComposition || engineOptions?.Profile == OcrExecutionProfile.General))
                throw new ContractException("UNSUPPORTED_PROFILE");
            var purpose = parsed.RootElement.GetProperty("purpose").GetString();
            if (parsed.RootElement.GetProperty("operation").GetString() == "ingest" && admissionOptions?.IntakeEnabled != true)
                throw new ContractException("UNSUPPORTED_PROFILE");
            if (purpose != "compare" && !(purpose == "authoritative" && admissionOptions?.AuthoritativeEnabled == true))
                throw new ContractException("UNSUPPORTED_PROFILE");
        }
        catch (TrustException error) { return await Quarantine(message, null, error.Code, ct); }
        catch (ContractException error) { return await Quarantine(message, null, error.Code, ct); }
        var existing = await jobs.ReadAsync(request.Job, ct);
        var expires = DateTimeOffset.Parse(header["admission_expires_at"], CultureInfo.InvariantCulture);
        if (existing is null && DateTimeOffset.UtcNow > expires)
            return await Quarantine(message, request.EventId.ToString(), "ADMISSION_EXPIRED", ct);
        var admission = await jobs.AdmitAsync(message.Body, ct);
        if (admission.Disposition == AdmissionDisposition.Conflict)
            return await Quarantine(message, request.EventId.ToString(), "REQUEST_CONFLICT", ct);
        var job = admission.Job!;
        if (job.State == JobState.Completed)
        {
            if (job.OutcomeBody is null) throw new ContractException("EXECUTION_BINDING");
            contracts.ValidateBinding(job.RequestBody, job.OutcomeBody);
            if (providers is not null) await execution.ReleaseTerminalCloudHoldsAsync(job.Key, ct);
            await streams.AcknowledgeAsync(message.Id, ct);
            return DeliveryDisposition.Duplicate;
        }
        if (!cloudComposition && engineOptions?.Profile != OcrExecutionProfile.General && message.DeliveryCount > options.MaximumDeliveryCount)
            return await Quarantine(message, request.EventId.ToString(), "DELIVERY_EXHAUSTED", ct);
        if (providers is not null && (await providers.ReadAsync(request.Job, ct)) is { } saved && saved.Progress.NextDueAt > DateTimeOffset.UtcNow)
            return DeliveryDisposition.Pending;
        var result = await ExecuteStoredAsync(job, ct);
        if (result is CompletionDisposition.LeaseLost or CompletionDisposition.Deferred) return DeliveryDisposition.Pending;
        if (result == CompletionDisposition.Conflict)
            return await Quarantine(message, request.EventId.ToString(), "TERMINAL_CONFLICT", ct);
        await streams.AcknowledgeAsync(message.Id, ct);
        logger.LogInformation("G5 receipt-only processing committed for {RequestId} with {Disposition}", request.Job.RequestId, result);
        return result == CompletionDisposition.Completed ? DeliveryDisposition.Completed : DeliveryDisposition.Duplicate;
    }

    private async Task<CompletionDisposition> ExecuteStoredAsync(JobSnapshot job, CancellationToken ct)
    {
        var lease = await jobs.TryAcquireAsync(job.Key, broker.ConsumerName, ct);
        if (lease is null) return CompletionDisposition.LeaseLost;
        if (job.AdmittedAt is null) throw new ContractException("EXECUTION_DEADLINE");
        using var body = JsonDocument.Parse(job.RequestBody);
        var deadline = job.AdmittedAt.Value.AddSeconds(body.RootElement.GetProperty("payload").GetProperty("deadline_seconds").GetInt32());
        var result = await execution.ExecuteAsync(lease, Guid.NewGuid(), deadline, ct);
        logger.LogInformation("G5 execution step for {RequestId} correlation {CorrelationId} returned {Disposition}",
            job.Key.RequestId, body.RootElement.GetProperty("correlation_id").GetString(), result);
        return result;
    }

    private async Task<DeliveryDisposition> Quarantine(StreamDelivery message, string? eventId, string reason, CancellationToken ct)
    {
        await streams.QuarantineAsync(message, eventId, reason, ct);
        await streams.AcknowledgeAsync(message.Id, ct);
        return DeliveryDisposition.Quarantined;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (OcrStorageException error) when (error.Kind != StorageFailureKind.Rejected)
                { logger.LogWarning("G5 job retained after {StorageFailureKind}", error.Kind); }
                catch (OcrTransportException error) when (error.Kind != TransportFailureKind.Rejected)
                { logger.LogWarning("G5 delivery retained after {TransportFailureKind}", error.Kind); }
                catch (ArtifactException error) when (error.Retryable)
                { logger.LogWarning("G5 artifacts retained after {SafeCode}", error.Code); }
                await Task.Delay(options.PollIntervalMilliseconds, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
