using OcrEventContracts = PaperlessAcl.Contracts.G5Contracts;
using OcrService.Application.Artifacts;
using OcrService.Application.Configuration;
using PaperlessAcl.Contracts;
using OcrService.Application.Providers;
using System.Text.Json;

namespace OcrService.Application.Jobs;

/// <summary>Executes one already admitted G5 job under its existing execution lease.
/// Only a known durable terminal commit releases this execution's I4 holds. The caller
/// supplies admission trust, the same durably retained absolute execution deadline on every
/// invocation, and broker ACK/recovery policy. This component does not choose the budget epoch.
/// </summary>
/// <param name="jobs">Service-owned durable job boundary.</param>
/// <param name="contracts">Validated event-contract boundary.</param>
/// <param name="processor">Application orchestrator that turns a retained request into a terminal outcome envelope.</param>
/// <param name="artifacts">Artifact adapter used under live request holds.</param>
/// <param name="options">Finite delivery, retry, publication and lease-renewal limits.</param>
/// <param name="providers">Durable provider-checkpoint boundary when cloud execution is composed.</param>
public sealed class OcrJobExecutor(IJobStore jobs, OcrJobEventContracts contracts, OcrJobProcessor processor,
    IArtifactStore artifacts, DeliveryOptions options, IProviderExecutionStore? providers = null)
{
    /// <summary>Runs a leased job with renewal and artifact holds, then commits its terminal outcome and outbox before releasing eligible holds.</summary>
    /// <remarks>Provider deferral leaves the request pending. Losing the lease cancels the linked processing scope. Uncertain cloud submissions retain their stable holds rather than authorizing local fallback.</remarks>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="outcomeEventId">Distinct terminal event identity, never the request event ID.</param>
    /// <param name="executionDeadline">Absolute retained execution deadline; recovery must not extend it.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced completion, duplicate/conflict, ownership-loss or deferral disposition.</returns>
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
            await ReleaseTerminalCloudHoldsAsync(job.Key, cancellationToken);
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
        // Renews execution ownership in the background and cancels processing when renewal is lost or storage fails.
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
        using var body = JsonDocument.Parse(job.RequestBody);
        var cloud = body.RootElement.GetProperty("schema_id").GetString() == OcrEventContracts.CloudSchemaId;
        var stable = lease.Job.RequestId.ToString("N") + "-" + lease.Job.Generation;
        var processingHolder = cloud ? "cloud-in-" + stable : "svc-in-" + lease.Token.ToString("N");
        var producerHolder = cloud ? "cloud-out-" + stable : "svc-out-" + lease.Token.ToString("N");
        try
        {
            await artifacts.AcquireHoldAsync(lease.Job.RequestId, processingHolder, ArtifactHoldRole.ServiceProcessing, processing.Token);
            await artifacts.AcquireHoldAsync(lease.Job.RequestId, producerHolder, ArtifactHoldRole.ServiceProducer, processing.Token);
            var outcome = await processor.ProcessAsync(job.RequestBody, outcomeEventId, processingHolder, producerHolder,
                processing.Token, executionDeadline, lease);
            processing.Token.ThrowIfCancellationRequested();
            using var outcomeDocument = JsonDocument.Parse(outcome);
            var failed = outcomeDocument.RootElement.GetProperty("event_type").GetString() == "OcrFailed";
            if (cloud && providers is not null && await providers.ReadAsync(lease.Job, processing.Token) is { } state &&
                (failed && state.Progress.Phase == ProviderExecutionPhase.ResultReady ||
                state.Progress.Phase is not (ProviderExecutionPhase.ResultReady or ProviderExecutionPhase.Failed or ProviderExecutionPhase.SubmissionUnknown)))
            {
                var unknown = state.Progress.Phase == ProviderExecutionPhase.SubmissionReserved;
                var failure = unknown ? ProviderExecutionFailure.SubmissionUnknown :
                    failed && outcomeDocument.RootElement.GetProperty("payload").GetProperty("category").GetString() == "deadline_exceeded"
                        ? ProviderExecutionFailure.DeadlineExceeded :
                    state.Progress.Phase == ProviderExecutionPhase.ResultReady ? ProviderExecutionFailure.InvalidResponse :
                    state.Progress.LastFailure ?? ProviderExecutionFailure.ProviderFailed;
                var saved = await providers.SaveAsync(lease, state.Revision, state.Progress with
                {
                    Phase = unknown ? ProviderExecutionPhase.SubmissionUnknown : ProviderExecutionPhase.Failed,
                    LastFailure = failure
                }, [], false, processing.Token);
                if (saved.Disposition is not (ProviderWriteDisposition.Applied or ProviderWriteDisposition.Duplicate))
                    return CompletionDisposition.LeaseLost;
            }
            var completed = await jobs.CompleteAsync(lease, outcome, processing.Token);
            await renewal.CancelAsync();
            await heartbeat;
            if (completed is CompletionDisposition.Completed or CompletionDisposition.Duplicate)
            {
                var retain = cloud && (providers is null || (await providers.ReadAsync(lease.Job, cancellationToken))?.RequiresReview == true);
                if (!retain)
                {
                    await artifacts.ReleaseHoldAsync(lease.Job.RequestId, processingHolder, cancellationToken);
                    await artifacts.ReleaseHoldAsync(lease.Job.RequestId, producerHolder, cancellationToken);
                }
            }
            return completed;
        }
        catch (ProviderDeferredException) { return CompletionDisposition.Deferred; }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (renewalFailure is not null) throw renewalFailure;
            return CompletionDisposition.LeaseLost;
        }
        finally { await renewal.CancelAsync(); await heartbeat; }
    }

    /// <summary>Releases stable cloud holds only for a bound terminal job whose provider checkpoint does not require review.</summary>
    /// <param name="key">Exact request and generation identity.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    public async Task ReleaseTerminalCloudHoldsAsync(JobKey key, CancellationToken ct)
    {
        if (providers is null) return;
        var job = await jobs.ReadAsync(key, ct);
        if (job is not { State: JobState.Completed, OutcomeBody: not null }) return;
        contracts.ValidateBinding(job.RequestBody, job.OutcomeBody);
        using var request = JsonDocument.Parse(job.RequestBody);
        if (request.RootElement.GetProperty("schema_id").GetString() != OcrEventContracts.CloudSchemaId) return;
        var saved = await providers.ReadAsync(key, ct);
        if (saved?.RequiresReview == true) return;
        var stable = key.RequestId.ToString("N") + "-" + key.Generation;
        await artifacts.ReleaseHoldAsync(key.RequestId, "cloud-in-" + stable, ct);
        await artifacts.ReleaseHoldAsync(key.RequestId, "cloud-out-" + stable, ct);
    }
}
