using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Messaging;

/// <summary>Publishes committed terminal events independently of request execution and confirms successful sends in PostgreSQL.</summary>
/// <param name="streams">Streams transport used for append and acknowledgement.</param>
/// <param name="outbox">Committed terminal outcomes awaiting publication confirmation.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="options">Finite delivery, retry, publication and lease-renewal limits.</param>
/// <param name="logger">Structured logger used for payload-free processing and failure observations.</param>
/// <param name="jobContracts">Selected event-version boundary; omission retains the synthetic validator.</param>
public sealed class OcrOutboxPublisher(IEventStreams streams, IOutbox outbox, EventContracts contracts,
    DeliveryOptions options, ILogger<OcrOutboxPublisher> logger, IJobEventContracts? jobContracts = null) : BackgroundService
{
    /// <summary>Selected terminal-event validator; unspecified callers retain the synthetic lane.</summary>
    private readonly IJobEventContracts events = jobContracts ?? new SyntheticJobEventContracts(contracts);

    /// <summary>Validates retained outbox identity and makes bounded sends before recording confirmed publication.</summary>
    /// <remarks>The outbox commit precedes all sends. Broker append and publication confirmation are not one transaction: a crash or uncertain append can cause duplicate delivery of the same immutable event. No OCR execution is repeated by this component.</remarks>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the number of confirmed sends and the bounded publication disposition.</returns>
    public async Task<PublicationBatch> PublishBatchAsync(CancellationToken cancellationToken = default)
    {
        var published = 0;
        foreach (var entry in await outbox.ReadPendingAsync(options.MaximumPendingOutcomes, cancellationToken))
        {
            var outcome = events.ReadOutcome(entry.Body);
            if (outcome.EventId != entry.EventId || outcome.Job != entry.Job) throw new ContractException("OUTBOX_BINDING");
            var accepted = false;
            for (var attempt = 0; attempt < options.MaximumPublicationAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await streams.PublishOutcomeAsync(entry.Body, cancellationToken);
                    accepted = true;
                    break;
                }
                catch (OcrTransportException error) when (error.Kind != TransportFailureKind.Rejected)
                {
                    logger.LogWarning("OCR outcome publication unconfirmed for {EventId} request {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} with {TransportFailureKind}",
                        entry.EventId, entry.Job.RequestId, outcome.CorrelationId, entry.Job.Generation, outcome.Provider, error.Kind);
                    if (attempt + 1 < options.MaximumPublicationAttempts)
                        await Task.Delay(options.PublicationBackoffMilliseconds, cancellationToken);
                }
                catch (OcrTransportException)
                { return new(published, PublicationDisposition.Rejected); }
            }
            if (!accepted) return new(published, PublicationDisposition.Pending);
            if (!await outbox.ConfirmPublishedAsync(entry.EventId, cancellationToken))
                return new(published, PublicationDisposition.Rejected);
            logger.LogInformation("OCR outcome publication confirmed for {RequestId} correlation {CorrelationId} generation {Generation} provider {Provider} event {EventId}",
                entry.Job.RequestId, outcome.CorrelationId, entry.Job.Generation, outcome.Provider, entry.EventId);
            published++;
        }
        return new(published, PublicationDisposition.Published);
    }

    /// <summary>Repeats bounded publication until shutdown, retaining uncertain work and pausing on explicit rejection.</summary>
    /// <param name="stoppingToken">Host shutdown signal for the background processing loop.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                PublicationBatch result;
                try { result = await PublishBatchAsync(stoppingToken); }
                catch (OcrStorageException error)
                {
                    logger.LogWarning("OCR outbox retained after {StorageFailureKind}", error.Kind);
                    if (error.Kind == StorageFailureKind.Rejected) return;
                    await Task.Delay(options.PublicationBackoffMilliseconds, stoppingToken);
                    continue;
                }
                if (result.Disposition == PublicationDisposition.Rejected)
                {
                    logger.LogWarning("OCR outbox publisher paused with {PublicationDisposition}; explicit recovery required", result.Disposition);
                    return;
                }
                await Task.Delay(result.Disposition == PublicationDisposition.Pending
                    ? options.PublicationBackoffMilliseconds : options.PollIntervalMilliseconds, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
