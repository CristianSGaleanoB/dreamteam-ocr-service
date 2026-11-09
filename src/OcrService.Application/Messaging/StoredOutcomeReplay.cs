using OcrService.Application.Configuration;
using OcrService.Application.Jobs;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Messaging;

public enum ReplayDisposition { Published, Pending, Rejected, NotTerminal }
public sealed record ReplayAudit(Guid OperationId, JobKey Job, int Send, ReplayDisposition Disposition);

public sealed class StoredOutcomeReplay(IJobStore jobs, IEventStreams streams, EventContracts contracts,
    DeliveryOptions policy, Action<ReplayAudit> audit, IJobEventContracts? jobContracts = null)
{
    private readonly IJobEventContracts events = jobContracts ?? new SyntheticJobEventContracts(contracts);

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
