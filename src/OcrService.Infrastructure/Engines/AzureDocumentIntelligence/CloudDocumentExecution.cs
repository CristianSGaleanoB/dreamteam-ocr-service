using System.Text;
using System.Text.Json;
using OcrService.Application.Engines;
using OcrService.Application.Jobs;
using OcrService.Application.Providers;
using PaperlessAcl.Contracts;

namespace OcrService.Infrastructure.Engines.AzureDocumentIntelligence;

/// <summary>Scheduling result of a single durable cloud execution step.</summary>
public enum CloudAdvanceDisposition {
    /// <summary>The execution exists but preparation evidence is not yet committed.</summary>
    PreparationRequired,
    /// <summary>Progress is retained for the next persisted due time.</summary>
    Deferred,
    /// <summary>Private text/evidence and any requested PDF are ready for qualification.</summary>
    ResultReady,
    /// <summary>A durable terminal provider failure is available.</summary>
    Failed,
    /// <summary>Remote acceptance is uncertain and requires review.</summary>
    SubmissionUnknown,
    /// <summary>The step could not commit with the supplied ownership or revision.</summary>
    LeaseLost }
/// <summary>Cloud-step disposition paired with the retained checkpoint snapshot.</summary>
/// <param name="Disposition">Classification of this bounded operation.</param>
/// <param name="Execution">Retained provider snapshot returned by the write.</param>
public sealed record CloudAdvanceResult(CloudAdvanceDisposition Disposition, ProviderExecutionSnapshot Execution);
/// <summary>Serializable preparation evidence used to recover exact page selection, extraction and archive intent.</summary>
/// <param name="Revision">Durable state or evidence revision.</param>
/// <param name="ExpectedPages">Exact ordered analyzed-page set.</param>
/// <param name="SearchablePdf">Whether remote recognition must produce a searchable PDF.</param>
/// <param name="Locale">Mapped single-language locale, or null for automatic detection.</param>
/// <param name="Pages">Retained Azure page-selection expression, or null when no explicit selection is required.</param>
/// <param name="Extraction">Document extraction and metadata evidence when available.</param>
/// <param name="OriginalInput">Whether recognition uses held original bytes rather than a prepared checkpoint payload.</param>
/// <param name="OutputType">Requested PDF or PDF/A output type.</param>
/// <param name="Finalized">Whether persisted outputs already passed archive qualification.</param>
public sealed record CloudPreparationCheckpoint(int Revision, int[] ExpectedPages, bool SearchablePdf, string? Locale = null, string? Pages = null,
    DocumentExtraction? Extraction = null, bool OriginalInput = false, string OutputType = "pdf", bool Finalized = false);
/// <summary>Positive polling and bounded backoff intervals used for persisted due-time scheduling.</summary>
/// <param name="PollInterval">Minimum ordinary poll spacing.</param>
/// <param name="InitialBackoff">Initial retry delay.</param>
/// <param name="MaximumBackoff">Upper bound on computed backoff before Retry-After/deadline handling.</param>
public sealed record CloudExecutionTiming(TimeSpan PollInterval, TimeSpan InitialBackoff, TimeSpan MaximumBackoff);

/// <summary>Advances private recognition checkpoints; shared job/outbox and public artifact finalization remain authoritative.</summary>
public sealed class CloudDocumentExecution
{
    /// <summary>Fenced private checkpoint storage; it does not replace shared job/outbox authority.</summary>
    private readonly IProviderExecutionStore store;
    /// <summary>Single-call Azure transport without hidden resubmission or polling.</summary>
    private readonly AzureDocumentClient client;
    /// <summary>Recognition-response validator and text normalizer.</summary>
    private readonly AzureResultMapper mapper;
    /// <summary>Finite remote transfer limits.</summary>
    private readonly AzureCallLimits limits;
    /// <summary>Polling and retry intervals used to persist the next due time.</summary>
    private readonly CloudExecutionTiming timing;
    /// <summary>Optional observer of actual remote-call readiness.</summary>
    private readonly AzureProviderState? health;
    /// <summary>Optional resource-wide persisted pacing and credential-failure gate.</summary>
    private readonly ICloudRequestGate? gate;
    /// <summary>Binds durable orchestration dependencies and rejects invalid scheduling intervals.</summary>
    /// <param name="store">Service-owned durable provider-checkpoint boundary.</param>
    /// <param name="client">Bounded Azure recognition adapter; durable execution owns scheduling and retries.</param>
    /// <param name="mapper">Recognition response validator and text mapper.</param>
    /// <param name="limits">Finite input, response and retry-delay bounds for one Azure call.</param>
    /// <param name="timing">Finite polling and backoff intervals.</param>
    /// <param name="health">Optional observer of actual provider responses.</param>
    /// <param name="gate">Optional persisted resource-wide pacing boundary.</param>
    public CloudDocumentExecution(IProviderExecutionStore store, AzureDocumentClient client, AzureResultMapper mapper,
        AzureCallLimits limits, CloudExecutionTiming timing, AzureProviderState? health = null, ICloudRequestGate? gate = null)
    {
        if (timing.PollInterval <= TimeSpan.Zero || timing.InitialBackoff <= TimeSpan.Zero || timing.MaximumBackoff < timing.InitialBackoff)
            throw new ArgumentException("Finite positive cloud scheduling intervals are required.", nameof(timing));
        this.store = store; this.client = client; this.mapper = mapper; this.limits = limits; this.timing = timing;
        this.health = health;
        this.gate = gate;
    }

    /// <summary>Performs the next due cloud step using persisted budgets, reserved submissions and the same saved remote operation.</summary>
    /// <remarks>A SubmissionReserved checkpoint encountered on entry becomes SubmissionUnknown: the preceding process may already have sent the POST. Definite 429 rejection can use the remaining submission budget; retryable reads reuse the saved operation ID. Counters commit before calls. No database transaction spans HTTP I/O and no terminal outcome is published here.</remarks>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the durable next-step disposition paired with its retained provider state.</returns>
    public Task<CloudAdvanceResult> AdvanceAsync(ExecutionLease lease, CancellationToken cancellationToken = default) =>
        AdvanceAsync(lease, null, cancellationToken);

    /// <summary>Performs the next due cloud step using persisted budgets, reserved submissions and the same saved remote operation.</summary>
    /// <remarks>A SubmissionReserved checkpoint encountered on entry becomes SubmissionUnknown: the preceding process may already have sent the POST. Definite 429 rejection can use the remaining submission budget; retryable reads reuse the saved operation ID. Counters commit before calls. No database transaction spans HTTP I/O and no terminal outcome is published here.</remarks>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="original">Held original bytes or private original source path.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the durable next-step disposition paired with its retained provider state.</returns>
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

    /// <summary>Persists the selected terminal provider failure under the existing lease and checkpoint revision.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="state">Retained provider snapshot used for revision-fenced progress.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <param name="failure">Safe provider failure retained with the terminal checkpoint.</param>
    /// <returns>A task yielding the durable next-step disposition paired with its retained provider state.</returns>
    private Task<CloudAdvanceResult> Fail(ExecutionLease lease, ProviderExecutionSnapshot state, CancellationToken ct, ProviderExecutionFailure? failure = null) =>
        Save(lease, state, state.Progress with { Phase = ProviderExecutionPhase.Failed,
            LastFailure = failure ?? state.Progress.LastFailure ?? ProviderExecutionFailure.ProviderFailed }, [], CloudAdvanceDisposition.Failed, false, ct);
    /// <summary>Commits phase and payload updates with revision fencing and maps ownership loss to a deferred recovery result.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="state">Retained provider snapshot used for revision-fenced progress.</param>
    /// <param name="progress">New durable provider phase, counters and due time.</param>
    /// <param name="payloads">Immutable private checkpoint payloads to persist with the state transition.</param>
    /// <param name="disposition">Scheduling disposition returned after the checkpoint update.</param>
    /// <param name="release">Whether the checkpoint commit relinquishes job execution ownership.</param>
    /// <param name="ct">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the durable next-step disposition paired with its retained provider state.</returns>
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
    /// <summary>Computes deadline-capped polling or jittered backoff, respecting a longer provider Retry-After.</summary>
    /// <param name="state">Retained provider snapshot used for revision-fenced progress.</param>
    /// <param name="retryAfter">Provider-supplied minimum delay, when valid.</param>
    /// <param name="failure">Whether to use failure backoff instead of the normal polling interval.</param>
    /// <returns>The bounded scheduling or parsed UTC timestamp.</returns>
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
    /// <summary>Returns the current time capped by the retained execution deadline.</summary>
    /// <param name="state">Retained provider snapshot used for revision-fenced progress.</param>
    /// <returns>The bounded scheduling or parsed UTC timestamp.</returns>
    private static DateTimeOffset DueNow(ProviderExecutionSnapshot state)
    {
        var now = DateTimeOffset.UtcNow;
        return state.Deadline <= now ? state.Deadline : now;
    }
    /// <summary>Maps a safe Azure failure name to its persisted provider classification.</summary>
    /// <param name="failure">Observed Azure failure kind to map into durable provider state.</param>
    /// <returns>The safe persisted provider failure classification.</returns>
    private static ProviderExecutionFailure Failure(AzureFailureKind? failure) =>
        Enum.TryParse<ProviderExecutionFailure>(failure?.ToString(), out var value) ? value : ProviderExecutionFailure.ProviderFailed;
}
