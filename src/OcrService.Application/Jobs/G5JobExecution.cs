using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using PaperlessAcl.Contracts;

namespace OcrService.Application.Jobs;

/// <summary>Executes one already admitted G5 job under its existing execution lease.
/// Only a known durable terminal commit releases this execution's I4 holds. The caller
/// supplies admission trust, the same durably retained absolute execution deadline on every
/// invocation, and broker ACK/recovery policy. This component does not choose the budget epoch.
/// This component is not registered in runtime composition.</summary>
public sealed class G5JobExecution(IJobStore jobs, G5JobEventContracts contracts, G5JobProcessor processor,
    IArtifactStore artifacts, DeliveryOptions options)
{
    public async Task<CompletionDisposition> ExecuteAsync(ExecutionLease lease, Guid outcomeEventId, DateTimeOffset executionDeadline,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.IsValid()) throw new ArgumentException("Explicit bounded delivery options are required.");
        var job = await jobs.ReadAsync(lease.Job, cancellationToken);
        if (job is null) return CompletionDisposition.LeaseLost;
        var request = contracts.ReadRequest(job.RequestBody);
        if (request.Job != lease.Job || job.Key != lease.Job) throw new ContractException("EXECUTION_BINDING");
        if (job.State == JobState.Completed)
        {
            if (job.OutcomeBody is null) throw new ContractException("EXECUTION_BINDING");
            contracts.ValidateBinding(job.RequestBody, job.OutcomeBody);
            return CompletionDisposition.Duplicate;
        }
        if (job.State != JobState.Leased || job.Lease?.Token != lease.Token || job.Lease.Owner != lease.Owner)
            return CompletionDisposition.LeaseLost;
        if (outcomeEventId == Guid.Empty || outcomeEventId == request.EventId)
            throw new ContractException("CAUSATION_BINDING");
        if (await jobs.RenewAsync(lease, cancellationToken) is null) return CompletionDisposition.LeaseLost;

        using var lost = new CancellationTokenSource();
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lost.Token);
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        OcrStorageException? renewalFailure = null;
        async Task Renew()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(options.LeaseRenewalMilliseconds, renewal.Token);
                    if (await jobs.RenewAsync(lease, renewal.Token) is null)
                    { await lost.CancelAsync(); return; }
                }
            }
            catch (OperationCanceledException) when (renewal.IsCancellationRequested) { }
            catch (OcrStorageException error)
            { renewalFailure = error; await lost.CancelAsync(); }
        }
        var heartbeat = Renew();
        var processingHolder = "svc-in-" + lease.Token.ToString("N");
        var producerHolder = "svc-out-" + lease.Token.ToString("N");
        try
        {
            await artifacts.AcquireHoldAsync(lease.Job.RequestId, processingHolder, ArtifactHoldRole.ServiceProcessing, processing.Token);
            await artifacts.AcquireHoldAsync(lease.Job.RequestId, producerHolder, ArtifactHoldRole.ServiceProducer, processing.Token);
            var outcome = await processor.ProcessAsync(job.RequestBody, outcomeEventId, processingHolder, producerHolder,
                processing.Token, executionDeadline);
            processing.Token.ThrowIfCancellationRequested();
            var completed = await jobs.CompleteAsync(lease, outcome, processing.Token);
            await renewal.CancelAsync();
            await heartbeat;
            if (completed is CompletionDisposition.Completed or CompletionDisposition.Duplicate)
            {
                await artifacts.ReleaseHoldAsync(lease.Job.RequestId, processingHolder, cancellationToken);
                await artifacts.ReleaseHoldAsync(lease.Job.RequestId, producerHolder, cancellationToken);
            }
            return completed;
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (renewalFailure is not null) throw renewalFailure;
            return CompletionDisposition.LeaseLost;
        }
        finally { await renewal.CancelAsync(); await heartbeat; }
    }
}
