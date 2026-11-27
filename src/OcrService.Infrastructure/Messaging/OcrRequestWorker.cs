using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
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
/// <param name="streams">Streams transport used for append and acknowledgement.</param>
/// <param name="jobs">Service-owned durable job boundary.</param>
/// <param name="outbox">Committed terminal outcomes awaiting publication confirmation.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="execution">Leased job executor that renews ownership and commits terminal outcomes with the outbox.</param>
/// <param name="trust">Configured event-origin verifier for the expected ACL principal.</param>
/// <param name="broker">Validated exact stream/group configuration and lease-owner identity.</param>
/// <param name="options">Finite delivery, retry, publication and lease-renewal limits.</param>
/// <param name="logger">Structured logger used for payload-free processing and failure observations.</param>
/// <param name="admissionOptions">Explicit processing, authoritative-purpose and intake admission switches.</param>
/// <param name="engineOptions">Local profile and finite execution limits.</param>
/// <param name="providers">Durable provider-checkpoint boundary when cloud execution is composed.</param>
/// <param name="cloudComposition">Whether cloud-capable General processing is composed.</param>
/// <param name="providerResolver">Manifest-bound provider selection validator used for new admission.</param>
public sealed class OcrRequestWorker(IEventStreams streams, IJobStore jobs, IOutbox outbox,
    OcrJobEventContracts contracts, OcrJobExecutor execution, EventVerifier trust,
    BrokerOptions broker, DeliveryOptions options, ILogger<OcrRequestWorker> logger,
    OcrAdmissionOptions? admissionOptions = null, EngineOptions? engineOptions = null,
    IProviderExecutionStore? providers = null, bool cloudComposition = false, OcrProviderResolver? providerResolver = null) : BackgroundService
{
    /// <summary>Honors outbox backpressure, advances due cloud recovery/cleanup and handles a bounded request batch.</summary>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the number of broker deliveries inspected in this iteration; due cloud recovery may also advance.</returns>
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

    /// <summary>Verifies origin and contracts, validates new provider admission, reuses durable jobs and acknowledges only terminal or quarantined delivery.</summary>
    /// <param name="message">Observed stream delivery whose durable disposition is being resolved.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the terminal, duplicate, pending or quarantine disposition for this delivery.</returns>
    public async Task<DeliveryDisposition> HandleAsync(StreamDelivery message, CancellationToken ct = default)
    {
        JobEventIdentity request;
        IReadOnlyDictionary<string, string> header;
        try
        {
            header = trust.Verify(message.Body, message.Trust, DateTimeOffset.UtcNow, TrustParties.Acl);
            request = contracts.ReadRequest(message.Body);
            using var parsed = JsonDocument.Parse(message.Body);
            if (OcrEventContracts.IsGeneralSchema(parsed.RootElement.GetProperty("schema_id").GetString()) !=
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
        if (existing is null)
        {
            using var parsed = JsonDocument.Parse(message.Body);
            var requestedProvider = request.Provider;
            try
            {
                if (providerResolver is not null)
                {
                    var digest = parsed.RootElement.GetProperty("snapshot").GetProperty("engine_manifest").GetProperty("digest").GetString()!;
                    if (providerResolver.ResolveNewRequest(digest).Policy.ProviderId != requestedProvider)
                        throw new InvalidOperationException("Conflicting OCR provider binding.");
                }
                else if (requestedProvider != OcrProviderPolicy.Local && !cloudComposition)
                    throw new InvalidOperationException("Azure OCR is unavailable.");
            }
            catch (InvalidOperationException)
            {
                return await Quarantine(message, request.EventId.ToString(), "PROVIDER_SELECTION", ct);
            }
        }
        var expires = DateTimeOffset.Parse(header["admission_expires_at"], CultureInfo.InvariantCulture);
        if (existing is null && DateTimeOffset.UtcNow > expires)
            return await Quarantine(message, request.EventId.ToString(), "ADMISSION_EXPIRED", ct);
        var admission = await jobs.AdmitAsync(message.Body, ct);
        if (admission.Disposition == AdmissionDisposition.Conflict)
            return await Quarantine(message, request.EventId.ToString(), "REQUEST_CONFLICT", ct);
        var job = admission.Job!;
        var retainedIdentity = contracts.ReadRequest(job.RequestBody);
        logger.LogInformation("OCR job admission for {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} returned {Disposition} in {State}",
            job.Key.RequestId, retainedIdentity.CorrelationId, job.Key.Generation, retainedIdentity.Provider, admission.Disposition, job.State);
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
        logger.LogInformation("OCR receipt-only processing committed for {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} with {Disposition}",
            job.Key.RequestId, retainedIdentity.CorrelationId, job.Key.Generation, retainedIdentity.Provider, result);
        return result == CompletionDisposition.Completed ? DeliveryDisposition.Completed : DeliveryDisposition.Duplicate;
    }

    /// <summary>Acquires a live lease and derives the unchanged absolute deadline from durable admission time.</summary>
    /// <param name="job">Retained request-generation record with lease and optional terminal outcome.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced completion, duplicate/conflict, ownership-loss or deferral disposition.</returns>
    private async Task<CompletionDisposition> ExecuteStoredAsync(JobSnapshot job, CancellationToken ct)
    {
        var lease = await jobs.TryAcquireAsync(job.Key, broker.ConsumerName, ct);
        if (lease is null) return CompletionDisposition.LeaseLost;
        if (job.AdmittedAt is null) throw new ContractException("EXECUTION_DEADLINE");
        using var body = JsonDocument.Parse(job.RequestBody);
        var deadline = job.AdmittedAt.Value.AddSeconds(body.RootElement.GetProperty("payload").GetProperty("deadline_seconds").GetInt32());
        var identity = contracts.ReadRequest(job.RequestBody);
        logger.LogInformation("OCR execution starting for {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} in {State}; resumed {Resumed}",
            job.Key.RequestId, identity.CorrelationId, job.Key.Generation, identity.Provider, job.State, job.Revision > 0);
        try
        {
            var result = await execution.ExecuteAsync(lease, Guid.NewGuid(), deadline, ct);
            string? outcomeType = null;
            if (result is CompletionDisposition.Completed or CompletionDisposition.Duplicate &&
                (await jobs.ReadAsync(job.Key, ct))?.OutcomeBody is { } outcome)
            {
                using var outcomeBody = JsonDocument.Parse(outcome);
                outcomeType = outcomeBody.RootElement.GetProperty("event_type").GetString();
            }
            logger.LogInformation("OCR execution step for {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} returned {Disposition} outcome {OutcomeType}",
                job.Key.RequestId, identity.CorrelationId, job.Key.Generation, identity.Provider, result, outcomeType);
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("OCR execution interrupted for {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} with {FailureType}; job retained",
                job.Key.RequestId, identity.CorrelationId, job.Key.Generation, identity.Provider, error.GetType().Name);
            throw;
        }
    }

    /// <summary>Persists safe rejection metadata before acknowledging the request entry.</summary>
    /// <param name="message">Observed stream delivery whose durable disposition is being resolved.</param>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="reason">Safe rejection code without event content.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the terminal, duplicate, pending or quarantine disposition for this delivery.</returns>
    private async Task<DeliveryDisposition> Quarantine(StreamDelivery message, string? eventId, string reason, CancellationToken ct)
    {
        await streams.QuarantineAsync(message, eventId, reason, ct);
        await streams.AcknowledgeAsync(message.Id, ct);
        logger.LogWarning(
            "OCR request quarantined: StreamId={StreamId}, EventId={EventId}, Reason={Reason}",
            message.Id, eventId, reason);
        return DeliveryDisposition.Quarantined;
    }

    /// <summary>Runs the request/recovery loop until shutdown, retaining recoverable storage, transport and artifact failures.</summary>
    /// <param name="stoppingToken">Host shutdown signal for the background processing loop.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (OcrStorageException error) when (error.Kind != StorageFailureKind.Rejected)
                { logger.LogWarning("OCR job retained after {StorageFailureKind}", error.Kind); }
                catch (OcrTransportException error) when (error.Kind != TransportFailureKind.Rejected)
                { logger.LogWarning("OCR delivery retained after {TransportFailureKind}", error.Kind); }
                catch (ArtifactException error) when (error.Retryable)
                { logger.LogWarning("OCR artifacts retained after {SafeCode}", error.Code); }
                await Task.Delay(options.PollIntervalMilliseconds, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
