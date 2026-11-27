using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using OcrService.Infrastructure.Trust;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Messaging;

/// <param name="trust">When set (Trust:Enabled), every request must carry a valid G3 signature from the ACL principal
/// before admission, and a first admission after <c>admission_expires_at</c> is quarantined without processing.</param>
/// <param name="streams">Streams transport used for append and acknowledgement.</param>
/// <param name="jobs">Service-owned durable job boundary.</param>
/// <param name="outbox">Committed terminal outcomes awaiting publication confirmation.</param>
/// <param name="processor">Isolated transport-test processor that returns synthetic outcomes without document OCR.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="broker">Validated exact stream/group configuration and lease-owner identity.</param>
/// <param name="options">Finite delivery, retry, publication and lease-renewal limits.</param>
/// <param name="logger">Structured logger used for payload-free processing and failure observations.</param>
/// <param name="clock">Optional clock for signing and admission/handle timing.</param>
public sealed class SyntheticOcrRequestWorker(IEventStreams streams, IJobStore jobs, IOutbox outbox, ISyntheticJobProcessor processor,
    EventContracts contracts, BrokerOptions broker, DeliveryOptions options, ILogger<SyntheticOcrRequestWorker> logger,
    EventVerifier? trust = null, TimeProvider? clock = null) : BackgroundService
{
    /// <summary>Clock used for first-admission expiry checks in this synthetic lane.</summary>
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    /// <summary>Applies outbox backpressure and bounded parallel handling to synthetic deliveries.</summary>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the number of broker deliveries inspected in this iteration; due cloud recovery may also advance.</returns>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if ((await outbox.ReadPendingAsync(options.MaximumPendingOutcomes, cancellationToken)).Count >= options.MaximumPendingOutcomes)
            return 0;
        var messages = await streams.ReadRequestsAsync(cancellationToken);
        await Parallel.ForEachAsync(messages, new ParallelOptions { CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = options.MaximumConcurrency }, async (message, ct) => await HandleAsync(message, ct));
        return messages.Count;
    }

    /// <summary>Validates synthetic scope, optionally verifies trust and leases work before terminal commit and acknowledgement.</summary>
    /// <param name="message">Observed stream delivery whose durable disposition is being resolved.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the terminal, duplicate, pending or quarantine disposition for this delivery.</returns>
    public async Task<DeliveryDisposition> HandleAsync(StreamDelivery message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OcrEvent request;
        try
        {
            request = contracts.Read(message.Body);
            if (!IntegrationPolicy.IsSynthetic(request)) throw new ContractException("UNSUPPORTED_PROFILE");
        }
        catch (ContractException error) { return await Quarantine(message, null, error.Code, cancellationToken); }
        using var scope = logger.BeginScope(new Dictionary<string, object>
            { ["request_id"] = request.RequestId, ["correlation_id"] = request.CorrelationId });
        if (trust is not null)
        {
            IReadOnlyDictionary<string, string> header;
            // Unverified identity fields are not echoed into the dead-letter record.
            try { header = trust.Verify(message.Body, message.Trust, time.GetUtcNow(), TrustParties.Acl); }
            catch (TrustException error) { return await Quarantine(message, null, error.Code, cancellationToken); }
            var expires = DateTimeOffset.Parse(header["admission_expires_at"], System.Globalization.CultureInfo.InvariantCulture);
            // G3: a first admission after the deadline fails visibly; a duplicate of an admitted request proceeds.
            if (time.GetUtcNow() > expires &&
                await jobs.ReadAsync(new JobKey(Guid.Parse(request.RequestId), request.AttemptGeneration), cancellationToken) is null)
                return await Quarantine(message, request.EventId, "ADMISSION_EXPIRED", cancellationToken);
        }
        var admission = await jobs.AdmitAsync(message.Body, cancellationToken);
        if (admission.Disposition == AdmissionDisposition.Conflict)
            return await Quarantine(message, request.EventId, "REQUEST_CONFLICT", cancellationToken);
        var key = new JobKey(Guid.Parse(request.RequestId), request.AttemptGeneration);
        var job = admission.Job!;
        if (job.State == JobState.Completed)
        {
            await streams.AcknowledgeAsync(message.Id, cancellationToken);
            return DeliveryDisposition.Duplicate;
        }
        var lease = await jobs.TryAcquireAsync(key, broker.ConsumerName, cancellationToken);
        if (lease is null) return DeliveryDisposition.Pending;
        if (message.DeliveryCount > options.MaximumDeliveryCount)
            return await Quarantine(message, request.EventId, "DELIVERY_EXHAUSTED", cancellationToken);
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ownershipLost = false;
        // Renews the synthetic job lease and cancels processing if storage or ownership is lost.
        async Task Renew()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(options.LeaseRenewalMilliseconds, renewal.Token);
                    if (await jobs.RenewAsync(lease, renewal.Token) is null)
                    { ownershipLost = true; await processing.CancelAsync(); return; }
                }
            }
            catch (OperationCanceledException) when (renewal.IsCancellationRequested) { }
            catch (OcrStorageException) { ownershipLost = true; await processing.CancelAsync(); }
        }
        var heartbeat = Renew();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(processing.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(decimal.ToInt32(request.Payload.GetProperty("deadline_seconds").GetDecimal())));
            OcrEvent outcome;
            try { outcome = await processor.ProcessAsync(request, deadline.Token); }
            catch (OperationCanceledException) when (!processing.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                outcome = request with
                {
                    EventType = OcrProtocol.Failed, SchemaId = OcrProtocol.SchemaId(OcrProtocol.Failed),
                    Producer = "ocr-service", EventId = Guid.NewGuid().ToString(), CausationId = request.EventId,
                    Payload = System.Text.Json.JsonSerializer.SerializeToElement(new
                    { disposition = "processing_failed", category = "deadline_exceeded", safe_code = "SYNTHETIC_DEADLINE", retryable = false })
                };
            }
            processing.Token.ThrowIfCancellationRequested();
            var result = await jobs.CompleteAsync(lease, contracts.Write(outcome), processing.Token);
            if (result == CompletionDisposition.LeaseLost) return DeliveryDisposition.Pending;
            if (result == CompletionDisposition.Conflict)
                return await Quarantine(message, request.EventId, "TERMINAL_CONFLICT", cancellationToken);
            await streams.AcknowledgeAsync(message.Id, cancellationToken);
            logger.LogInformation("Synthetic OCR delivery completed with {Disposition}", result);
            return result == CompletionDisposition.Completed ? DeliveryDisposition.Completed : DeliveryDisposition.Duplicate;
        }
        catch (OperationCanceledException) when (ownershipLost && !cancellationToken.IsCancellationRequested)
        { return DeliveryDisposition.Pending; }
        finally { await renewal.CancelAsync(); await heartbeat; }
    }

    /// <summary>Writes safe synthetic rejection metadata before acknowledging its stream entry.</summary>
    /// <param name="message">Observed stream delivery whose durable disposition is being resolved.</param>
    /// <param name="eventId">Stable event identity used for confirmation or quarantine.</param>
    /// <param name="reason">Safe rejection code without event content.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the terminal, duplicate, pending or quarantine disposition for this delivery.</returns>
    private async Task<DeliveryDisposition> Quarantine(StreamDelivery message, string? eventId, string reason, CancellationToken ct)
    {
        await streams.QuarantineAsync(message, eventId, reason, ct);
        await streams.AcknowledgeAsync(message.Id, ct);
        logger.LogWarning("Synthetic OCR request quarantined with {Reason}", reason);
        return DeliveryDisposition.Quarantined;
    }

    /// <summary>Runs bounded synthetic delivery cycles and retains recoverable storage/transport failures until shutdown.</summary>
    /// <param name="stoppingToken">Host shutdown signal for the background processing loop.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (OcrStorageException error) when (error.Kind != StorageFailureKind.Rejected)
                { logger.LogWarning("OCR request remains pending after {StorageFailureKind}", error.Kind); }
                catch (OcrTransportException error) when (error.Kind != TransportFailureKind.Rejected)
                { logger.LogWarning("OCR delivery remains pending after {TransportFailureKind}", error.Kind); }
                await Task.Delay(options.PollIntervalMilliseconds, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
