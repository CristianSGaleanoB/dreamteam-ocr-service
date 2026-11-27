using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Messaging;

/// <summary>Result of replaying an already committed outcome without rerunning OCR.</summary>
public enum ReplayDisposition {
    /// <summary>At least one replay append was confirmed.</summary>
    Published,
    /// <summary>The bounded send sequence did not establish publication.</summary>
    Pending,
    /// <summary>The broker rejected the send before any uncertain attempt.</summary>
    Rejected,
    /// <summary>No complete bound outcome was available to replay.</summary>
    NotTerminal }
/// <summary>Payload-free audit observation for one replay operation and send attempt.</summary>
/// <param name="OperationId">Replay audit identity shared by the bounded send attempts.</param>
/// <param name="Job">Request and generation owning this record.</param>
/// <param name="Send">One-based send-attempt counter; zero means no terminal replay was available.</param>
/// <param name="Disposition">Classification of this bounded operation.</param>
public sealed record ReplayAudit(Guid OperationId, JobKey Job, int Send, ReplayDisposition Disposition);

/// <summary>Re-publishes a validated retained terminal outcome under a bounded retry policy.</summary>
/// <param name="jobs">Service-owned durable job boundary.</param>
/// <param name="streams">Streams transport used for append and acknowledgement.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="policy">Finite delivery, retry, publication and lease-renewal limits.</param>
/// <param name="audit">Payload-free observer for replay attempts and dispositions.</param>
/// <param name="jobContracts">Selected event-version boundary; omission retains the synthetic validator.</param>
public sealed class StoredOutcomeReplay(IJobStore jobs, IEventStreams streams, EventContracts contracts,
    DeliveryOptions policy, Action<ReplayAudit> audit, IJobEventContracts? jobContracts = null)
{
    /// <summary>Selected event-version boundary; unspecified callers retain synthetic validation.</summary>
    private readonly IJobEventContracts events = jobContracts ?? new SyntheticJobEventContracts(contracts);

    /// <summary>Validates terminal identity and reuses the exact stored outcome, retaining uncertainty across bounded sends.</summary>
    /// <param name="key">Exact request and generation identity.</param>
    /// <param name="operationId">Independent replay audit identity; the retained outcome event identity is unchanged.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding confirmed, pending, rejected or not-terminal replay knowledge without rerunning OCR.</returns>
    public async Task<ReplayDisposition> ReplayAsync(JobKey key, Guid operationId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (operationId == Guid.Empty || key.RequestId == Guid.Empty || key.Generation < 1 || !policy.IsValid())
            throw new ArgumentException("Explicit bounded replay policy and operation identity required.");
        var job = await jobs.ReadAsync(key, cancellationToken);
        if (job is null || job.State != JobState.Completed || job.OutcomeBody is null)
        {
            audit(new(operationId, key, 0, ReplayDisposition.NotTerminal));
            return ReplayDisposition.NotTerminal;
        }
        var request = events.ReadRequest(job.RequestBody);
        var outcome = events.ReadOutcome(job.OutcomeBody);
        if (job.Key != key || request.Job != key || outcome.Job != key) throw new ContractException("REPLAY_BINDING");
        events.ValidateBinding(job.RequestBody, job.OutcomeBody);
        var uncertain = false;
        for (var send = 1; send <= policy.MaximumPublicationAttempts; send++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            audit(new(operationId, key, send, ReplayDisposition.Pending));
            try
            {
                await streams.PublishOutcomeAsync(job.OutcomeBody, cancellationToken);
                audit(new(operationId, key, send, ReplayDisposition.Published));
                return ReplayDisposition.Published;
            }
            catch (OcrTransportException error) when (error.Kind == TransportFailureKind.Rejected)
            {
                var disposition = uncertain ? ReplayDisposition.Pending : ReplayDisposition.Rejected;
                audit(new(operationId, key, send, disposition));
                return disposition;
            }
            catch (OcrTransportException)
            {
                uncertain = true;
                if (send < policy.MaximumPublicationAttempts)
                    await Task.Delay(policy.PublicationBackoffMilliseconds, cancellationToken);
            }
        }
        return ReplayDisposition.Pending;
    }
}
