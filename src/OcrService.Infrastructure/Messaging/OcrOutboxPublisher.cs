using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using OcrService.Application.Messaging;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Messaging;

public sealed class OcrOutboxPublisher(IEventStreams streams, IOutbox outbox, EventContracts contracts,
    DeliveryOptions options, ILogger<OcrOutboxPublisher> logger, IJobEventContracts? jobContracts = null) : BackgroundService
{
    private readonly IJobEventContracts events = jobContracts ?? new SyntheticJobEventContracts(contracts);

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
                    logger.LogWarning("OCR outcome publication unconfirmed for {EventId} with {TransportFailureKind}", entry.EventId, error.Kind);
                    if (attempt + 1 < options.MaximumPublicationAttempts)
                        await Task.Delay(options.PublicationBackoffMilliseconds, cancellationToken);
                }
                catch (OcrTransportException)
                { return new(published, PublicationDisposition.Rejected); }
            }
            if (!accepted) return new(published, PublicationDisposition.Pending);
            if (!await outbox.ConfirmPublishedAsync(entry.EventId, cancellationToken))
                return new(published, PublicationDisposition.Rejected);
            logger.LogInformation("OCR outcome publication confirmed for {RequestId} generation {Generation} event {EventId}",
                entry.Job.RequestId, entry.Job.Generation, entry.EventId);
            published++;
        }
        return new(published, PublicationDisposition.Published);
    }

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
