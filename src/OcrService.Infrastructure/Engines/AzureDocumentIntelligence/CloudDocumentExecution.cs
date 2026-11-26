using System.Text;
using System.Text.Json;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

public enum CloudAdvanceDisposition { PreparationRequired, Deferred, ResultReady, Failed, SubmissionUnknown, LeaseLost }
public sealed record CloudAdvanceResult(CloudAdvanceDisposition Disposition, ProviderExecutionSnapshot Execution);
public sealed record CloudPreparationCheckpoint(int Revision, int[] ExpectedPages, bool SearchablePdf, string? Locale = null, string? Pages = null,
    DocumentExtraction? Extraction = null, bool OriginalInput = false, string OutputType = "pdf", bool Finalized = false);
public sealed record CloudExecutionTiming(TimeSpan PollInterval, TimeSpan InitialBackoff, TimeSpan MaximumBackoff);

/// <summary>Advances private recognition checkpoints; shared job/outbox and public artifact finalization remain authoritative.</summary>
public sealed class CloudDocumentExecution
{
    private readonly IProviderExecutionStore store;
    private readonly AzureDocumentClient client;
    private readonly AzureResultMapper mapper;
    private readonly AzureCallLimits limits;
    private readonly CloudExecutionTiming timing;
    private readonly AzureProviderState? health;
    private readonly ICloudRequestGate? gate;
    public CloudDocumentExecution(IProviderExecutionStore store, AzureDocumentClient client, AzureResultMapper mapper,
        AzureCallLimits limits, CloudExecutionTiming timing, AzureProviderState? health = null, ICloudRequestGate? gate = null)
    {
        if (timing.PollInterval <= TimeSpan.Zero || timing.InitialBackoff <= TimeSpan.Zero || timing.MaximumBackoff < timing.InitialBackoff)
            throw new ArgumentException("Finite positive cloud scheduling intervals are required.", nameof(timing));
        this.store = store; this.client = client; this.mapper = mapper; this.limits = limits; this.timing = timing;
        this.health = health;
        this.gate = gate;
    }

    public Task<CloudAdvanceResult> AdvanceAsync(ExecutionLease lease, CancellationToken cancellationToken = default) =>
        AdvanceAsync(lease, null, cancellationToken);

    public async Task<CloudAdvanceResult> AdvanceAsync(ExecutionLease lease, ReadOnlyMemory<byte>? original, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = await store.ReadAsync(lease.Job, cancellationToken) ?? throw new InvalidDataException("Cloud execution is not initialized.");
        var phase = state.Progress.Phase;
        if (state.RequiresReview || phase == ProviderExecutionPhase.SubmissionUnknown) return new(CloudAdvanceDisposition.SubmissionUnknown, state);
        if (phase == ProviderExecutionPhase.ResultReady) return new(CloudAdvanceDisposition.ResultReady, state);
        if (phase is ProviderExecutionPhase.Failed or ProviderExecutionPhase.Terminal) return new(CloudAdvanceDisposition.Failed, state);
        // A reservation observed on entry may already have reached Azure, even if no ID was saved.
        if (phase == ProviderExecutionPhase.SubmissionReserved)
            return await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.SubmissionUnknown, LastFailure = ProviderExecutionFailure.SubmissionUnknown }, [], CloudAdvanceDisposition.SubmissionUnknown, false, cancellationToken);
        if (state.Deadline <= DateTimeOffset.UtcNow) return await Fail(lease, state, cancellationToken, ProviderExecutionFailure.DeadlineExceeded);
        if (state.Progress.NextDueAt > DateTimeOffset.UtcNow)
            return await Save(lease, state, state.Progress, [], CloudAdvanceDisposition.Deferred, true, cancellationToken);
        if (phase == ProviderExecutionPhase.Preparing) return new(CloudAdvanceDisposition.PreparationRequired, state);
        CloudPreparationCheckpoint evidence;
        try
        {
            var bytes = await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.PreparedEvidence, cancellationToken);
            evidence = JsonSerializer.Deserialize<CloudPreparationCheckpoint>(bytes) ?? throw new InvalidDataException();
            if (evidence.Revision != 1 || evidence.ExpectedPages is not { Length: > 0 } || evidence.ExpectedPages.Any(p => p <= 0) ||
                !evidence.ExpectedPages.SequenceEqual(evidence.ExpectedPages.Distinct().Order())) throw new InvalidDataException();
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        { return await Fail(lease, state, cancellationToken); }

        if (phase is ProviderExecutionPhase.Prepared or ProviderExecutionPhase.Rejected)
        {
            if (state.Progress.SubmissionAttempts >= state.Limits.MaximumSubmissionAttempts ||
                phase == ProviderExecutionPhase.Rejected && state.Progress.RejectionStatus != 429)
                return await Fail(lease, state, cancellationToken, state.Progress.LastFailure ?? ProviderExecutionFailure.RetryExhausted);
            if (gate is not null && await gate.ReserveAsync(state, true, cancellationToken) is { } submitDue)
                return await Save(lease, state, state.Progress with { NextDueAt = submitDue }, [], CloudAdvanceDisposition.Deferred, true, cancellationToken);
            var content = evidence.OriginalInput ? original?.ToArray() ?? throw new InvalidDataException("Held original is required.")
                : await store.ReadPayloadAsync(lease.Job, ProviderPayloadKind.PreparedInput, cancellationToken);
            var reservation = await Save(lease, state, state.Progress with
            {
                Phase = ProviderExecutionPhase.SubmissionReserved, SubmissionId = Guid.NewGuid(), RejectionStatus = null,
                SubmissionAttempts = state.Progress.SubmissionAttempts + 1
            }, [], CloudAdvanceDisposition.Deferred, false, cancellationToken);
            if (reservation.Disposition != CloudAdvanceDisposition.Deferred) return reservation;
            state = reservation.Execution;
            // Only a positively observed fenced commit above permits this one POST. Unknown commits propagate.
            var response = await client.SubmitAsync(state, new(content, evidence.SearchablePdf, evidence.Locale, evidence.Pages), limits, cancellationToken);
            health?.Observe(response);
            AzureProviderTelemetry.Record("submit", response);
            if (gate is not null) await gate.ObserveAsync(response, cancellationToken);
            if (response.Disposition == AzureCallDisposition.Accepted)
                return await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.Submitted, OperationId = response.OperationId,
                    NextDueAt = NextDue(state, response.RetryAfter, false) }, [], CloudAdvanceDisposition.Deferred, true, cancellationToken);
            if (response.Disposition == AzureCallDisposition.Rejected)
            {
                var rejected = await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.Rejected, RejectionStatus = response.HttpStatus,
                    NextDueAt = NextDue(state, response.RetryAfter, true), LastFailure = Failure(response.Failure) }, [], CloudAdvanceDisposition.Deferred, false, cancellationToken);
                if (rejected.Disposition == CloudAdvanceDisposition.LeaseLost) return rejected;
                return response.HttpStatus == 429 && rejected.Execution.Progress.SubmissionAttempts < state.Limits.MaximumSubmissionAttempts
                    ? await Save(lease, rejected.Execution, rejected.Execution.Progress, [], CloudAdvanceDisposition.Deferred, true, cancellationToken)
                    : await Fail(lease, rejected.Execution, cancellationToken);
            }
            return await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.SubmissionUnknown, LastFailure = ProviderExecutionFailure.SubmissionUnknown }, [], CloudAdvanceDisposition.SubmissionUnknown, false, cancellationToken);
        }
        if (phase is not (ProviderExecutionPhase.Submitted or ProviderExecutionPhase.Retrieving)) throw new InvalidDataException("Invalid cloud execution phase.");
        if (phase == ProviderExecutionPhase.Retrieving && !evidence.SearchablePdf)
            return await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.ResultReady }, [], CloudAdvanceDisposition.ResultReady, false, cancellationToken);
        if (state.Progress.StatusCalls >= state.Limits.MaximumStatusCalls || state.Progress.ReadFailures >= state.Limits.MaximumReadFailures)
            return await Fail(lease, state, cancellationToken, ProviderExecutionFailure.RetryExhausted);
        if (gate is not null && await gate.ReserveAsync(state, false, cancellationToken) is { } readDue)
            return await Save(lease, state, state.Progress with { NextDueAt = readDue }, [], CloudAdvanceDisposition.Deferred, true, cancellationToken);
        var budget = await Save(lease, state, state.Progress with { StatusCalls = state.Progress.StatusCalls + 1 }, [], CloudAdvanceDisposition.Deferred, false, cancellationToken);
        if (budget.Disposition != CloudAdvanceDisposition.Deferred) return budget;
        state = budget.Execution;
        var read = phase == ProviderExecutionPhase.Submitted ? await client.PollAsync(state, limits, cancellationToken)
            : await client.DownloadPdfAsync(state, limits, cancellationToken);
        health?.Observe(read);
        AzureProviderTelemetry.Record(phase == ProviderExecutionPhase.Submitted ? "poll" : "pdf", read);
        if (gate is not null) await gate.ObserveAsync(read, cancellationToken);
        if (read.Disposition == AzureCallDisposition.Pending)
            return await Save(lease, state, state.Progress with { NextDueAt = NextDue(state, read.RetryAfter, false) }, [], CloudAdvanceDisposition.Deferred, true, cancellationToken);
        if (read.Disposition == AzureCallDisposition.Succeeded)
        {
            AzureReadResult mapped;
            try { mapped = mapper.MapReadResult(read.Content!, evidence.ExpectedPages); }
            catch (OcrProcessingException) { return await Fail(lease, state, cancellationToken, ProviderExecutionFailure.InvalidResponse); }
            return await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.Retrieving, NextDueAt = DueNow(state) },
                [new(ProviderPayloadKind.ResultText, Encoding.UTF8.GetBytes(mapped.Text)),
                 new(ProviderPayloadKind.ResultEvidence, JsonSerializer.SerializeToUtf8Bytes(evidence))], CloudAdvanceDisposition.Deferred, true, cancellationToken);
        }
        if (read.Disposition == AzureCallDisposition.Downloaded)
            return await Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.ResultReady },
                [new(ProviderPayloadKind.ResultPdf, read.Content!)], CloudAdvanceDisposition.ResultReady, false, cancellationToken);
        if (read.Failure is AzureFailureKind.Network or AzureFailureKind.Timeout or AzureFailureKind.Throttled or AzureFailureKind.ProviderUnavailable)
        {
            var progress = state.Progress with { ReadFailures = state.Progress.ReadFailures + 1, NextDueAt = NextDue(state, read.RetryAfter, true), LastFailure = Failure(read.Failure) };
            if (progress.ReadFailures >= state.Limits.MaximumReadFailures || progress.StatusCalls >= state.Limits.MaximumStatusCalls)
                return await Fail(lease, state with { Progress = progress }, cancellationToken, ProviderExecutionFailure.RetryExhausted);
            return await Save(lease, state, progress, [], CloudAdvanceDisposition.Deferred, true, cancellationToken);
        }
        return await Fail(lease, state, cancellationToken, Failure(read.Failure));
    }

    private Task<CloudAdvanceResult> Fail(ExecutionLease lease, ProviderExecutionSnapshot state, CancellationToken ct, ProviderExecutionFailure? failure = null) =>
        Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.Failed,
            LastFailure = failure ?? state.Progress.LastFailure ?? ProviderExecutionFailure.ProviderFailed }, [], CloudAdvanceDisposition.Failed, false, ct);
    private async Task<CloudAdvanceResult> Save(ExecutionLease lease, ProviderExecutionSnapshot state, ProviderProgress progress,
        IReadOnlyList<ProviderPayloadWrite> payloads, CloudAdvanceDisposition disposition, bool release, CancellationToken ct)
    {
        var saved = await store.SaveAsync(lease, state.Revision, progress, payloads, release, ct);
        if (saved.Disposition is ProviderWriteDisposition.LeaseLost or ProviderWriteDisposition.Conflict)
            return new(CloudAdvanceDisposition.LeaseLost, saved.Execution ?? state);
        if (saved.Disposition == ProviderWriteDisposition.CapacityUnavailable)
        {
            if (payloads.Count == 0) throw new OcrStorageException(StorageFailureKind.Rejected);
            return await Fail(lease, state, ct, ProviderExecutionFailure.CapacityUnavailable);
        }
        if (saved.Disposition is not (ProviderWriteDisposition.Applied or ProviderWriteDisposition.Duplicate))
            throw new OcrStorageException(StorageFailureKind.OutcomeUnknown);
        return new(disposition, saved.Execution ?? throw new InvalidDataException("Checkpoint update did not return its retained state."));
    }
    private DateTimeOffset NextDue(ProviderExecutionSnapshot state, TimeSpan? retryAfter, bool failure)
    {
        var ticks = failure ? timing.InitialBackoff.Ticks : timing.PollInterval.Ticks;
        if (failure)
        {
            var attempts = Math.Max(state.Progress.SubmissionAttempts, state.Progress.ReadFailures + 1);
            for (var i = 1; i < attempts && ticks < timing.MaximumBackoff.Ticks; i++)
                ticks = ticks > timing.MaximumBackoff.Ticks / 2 ? timing.MaximumBackoff.Ticks : ticks * 2;
            ticks = (long)(ticks * (0.5 + Random.Shared.NextDouble() * 0.5));
        }
        var delay = TimeSpan.FromTicks(Math.Max(timing.PollInterval.Ticks, ticks));
        if (retryAfter > delay) delay = retryAfter.Value;
        var now = DateTimeOffset.UtcNow;
        return state.Deadline - now <= delay ? state.Deadline : now + delay;
    }
    private static DateTimeOffset DueNow(ProviderExecutionSnapshot state)
    {
        var now = DateTimeOffset.UtcNow;
        return state.Deadline <= now ? state.Deadline : now;
    }
    private static ProviderExecutionFailure Failure(AzureFailureKind? failure) =>
        Enum.TryParse<ProviderExecutionFailure>(failure?.ToString(), out var value) ? value : ProviderExecutionFailure.ProviderFailed;
}
