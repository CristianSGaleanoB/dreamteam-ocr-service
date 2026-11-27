using OcrService.Application.Jobs;

namespace OcrService.Application.Providers;

/// <summary>Durable cloud checkpoint phase, separate from the shared terminal job state.</summary>
public enum ProviderExecutionPhase {
    /// <summary>Provider identity and storage reservation exist; document preparation is pending.</summary>
    Preparing,
    /// <summary>Preparation and evidence are durably available for submission.</summary>
    Prepared,
    /// <summary>A fenced submission attempt is committed; recovery cannot assume the POST was unsent.</summary>
    SubmissionReserved,
    /// <summary>A definite remote rejection was retained; only the implemented policy permits resubmission.</summary>
    Rejected,
    /// <summary>The accepted remote operation identifier is durably known.</summary>
    Submitted,
    /// <summary>Recognition succeeded and remaining result retrieval is pending.</summary>
    Retrieving,
    /// <summary>Private result payloads are available for shared output qualification.</summary>
    ResultReady,
    /// <summary>Acceptance cannot be established; automatic resubmission is unsafe.</summary>
    SubmissionUnknown,
    /// <summary>A terminal provider failure classification is retained.</summary>
    Failed,
    /// <summary>Provider processing is terminal and cannot advance normally.</summary>
    Terminal }
/// <summary>Private immutable checkpoint payload role; these are not public artifact descriptors.</summary>
public enum ProviderPayloadKind {
    /// <summary>Bytes prepared for remote recognition.</summary>
    PreparedInput,
    /// <summary>Preparation options and page/extraction evidence.</summary>
    PreparedEvidence,
    /// <summary>Recognized or extracted UTF-8 text.</summary>
    ResultText,
    /// <summary>Evidence needed to reconstruct and qualify the result.</summary>
    ResultEvidence,
    /// <summary>Downloaded or finalized result PDF bytes.</summary>
    ResultPdf }
/// <summary>Outcome of a fenced checkpoint write.</summary>
public enum ProviderWriteDisposition {
    /// <summary>The requested checkpoint update committed.</summary>
    Applied,
    /// <summary>The same immutable state or payload was already retained.</summary>
    Duplicate,
    /// <summary>The supplied lease cannot authorize the update.</summary>
    LeaseLost,
    /// <summary>The expected revision or immutable binding differs.</summary>
    Conflict,
    /// <summary>The aggregate or execution reservation cannot accommodate the write.</summary>
    CapacityUnavailable }
/// <summary>Persistable provider failure categories without external response bodies.</summary>
public enum ProviderExecutionFailure {
    /// <summary>The retained execution deadline expired.</summary>
    DeadlineExceeded,
    /// <summary>A persisted attempt or read budget was exhausted.</summary>
    RetryExhausted,
    /// <summary>The provider rejected authentication.</summary>
    Authentication,
    /// <summary>The provider rejected the requested operation.</summary>
    Authorization,
    /// <summary>The remote request was invalid.</summary>
    InvalidRequest,
    /// <summary>The provider does not support the submitted content.</summary>
    UnsupportedContent,
    /// <summary>The submitted content exceeds an enforced size bound.</summary>
    ContentTooLarge,
    /// <summary>The response or result failed validation.</summary>
    InvalidResponse,
    /// <summary>The checkpoint reservation or execution capacity is unavailable.</summary>
    CapacityUnavailable,
    /// <summary>The provider reported an unclassified terminal failure.</summary>
    ProviderFailed,
    /// <summary>Transport failed during a remote request.</summary>
    Network,
    /// <summary>The provider rate-limited the operation.</summary>
    Throttled,
    /// <summary>A remote request exceeded its bounded wait.</summary>
    Timeout,
    /// <summary>The remote service was unavailable.</summary>
    ProviderUnavailable,
    /// <summary>The saved remote operation could not be found.</summary>
    OperationMissing,
    /// <summary>Remote acceptance remains uncertain and requires review.</summary>
    SubmissionUnknown }

/// <summary>Immutable policy, resource alias, model and API version retained for recovery.</summary>
/// <param name="Policy">Immutable measured provider policy.</param>
/// <param name="ResourceAlias">Non-secret provider resource identity.</param>
/// <param name="ModelId">Recognition model fixed for retained execution.</param>
/// <param name="ApiVersion">API version fixed for retained execution.</param>
public sealed record ProviderExecutionBinding(OcrProviderPolicy Policy, string ResourceAlias, string ModelId, string ApiVersion);
/// <summary>Persisted attempt and read budgets that recovery must not reset.</summary>
/// <param name="MaximumSubmissionAttempts">Persisted submission-attempt budget.</param>
/// <param name="MaximumStatusCalls">Persisted status/result-read budget.</param>
/// <param name="MaximumReadFailures">Persisted retryable-read-failure budget.</param>
public sealed record ProviderExecutionLimits(int MaximumSubmissionAttempts, int MaximumStatusCalls, int MaximumReadFailures);
/// <summary>Durable phase, due time, remote identities and consumed attempt counters.</summary>
/// <param name="Phase">Durable provider execution phase.</param>
/// <param name="NextDueAt">Earliest time the next provider step may execute.</param>
/// <param name="SubmissionId">Identity of the fenced remote submission reservation.</param>
/// <param name="OperationId">Accepted Azure operation identifier, or null until positively known.</param>
/// <param name="SubmissionAttempts">Submission attempts already reserved.</param>
/// <param name="StatusCalls">Status/result-read calls already reserved.</param>
/// <param name="ReadFailures">Retryable read failures already consumed.</param>
/// <param name="RejectionStatus">Definite remote rejection status, if retained.</param>
/// <param name="LastFailure">Last persisted safe provider failure category.</param>
public sealed record ProviderProgress(ProviderExecutionPhase Phase, DateTimeOffset NextDueAt,
    Guid? SubmissionId = null, Guid? OperationId = null, int SubmissionAttempts = 0, int StatusCalls = 0,
    int ReadFailures = 0, int? RejectionStatus = null, ProviderExecutionFailure? LastFailure = null);
/// <summary>Private checkpoint content to persist under an immutable payload role.</summary>
/// <param name="Kind">Private payload role.</param>
/// <param name="Content">Immutable private checkpoint bytes to persist under the selected payload role.</param>
public sealed record ProviderPayloadWrite(ProviderPayloadKind Kind, ReadOnlyMemory<byte> Content);
/// <summary>Digest and length used to verify a private checkpoint payload.</summary>
/// <param name="Kind">Private payload role.</param>
/// <param name="Sha256">Lowercase SHA-256 identity of the retained payload.</param>
/// <param name="ByteLength">Exact payload length in bytes.</param>
public sealed record ProviderPayloadDescriptor(ProviderPayloadKind Kind, string Sha256, int ByteLength);
/// <summary>Durable provider execution including binding, revision, capacity reservation, holds and payload descriptors.</summary>
/// <param name="Job">Request and generation owning this record.</param>
/// <param name="Binding">Immutable provider execution identity.</param>
/// <param name="Limits">Persisted finite execution budgets.</param>
/// <param name="Deadline">Original absolute execution deadline.</param>
/// <param name="Progress">Persisted phase, counters and due time.</param>
/// <param name="Revision">Durable state or evidence revision.</param>
/// <param name="ReservedBytes">Aggregate checkpoint capacity reserved for this execution.</param>
/// <param name="UsedBytes">Retained private payload bytes.</param>
/// <param name="MaximumPayloadBytes">Maximum size of one private payload.</param>
/// <param name="ProcessingHolder">Stable hold protecting original input.</param>
/// <param name="ProducerHolder">Stable hold protecting produced output.</param>
/// <param name="RequiresReview">Whether remote uncertainty forbids automatic progress and cleanup.</param>
/// <param name="CleanupEligible">Whether terminal proof and retention permit payload deletion.</param>
/// <param name="Payloads">Verified private checkpoint payload descriptors.</param>
public sealed record ProviderExecutionSnapshot(JobKey Job, ProviderExecutionBinding Binding, ProviderExecutionLimits Limits,
    DateTimeOffset Deadline, ProviderProgress Progress, long Revision, long ReservedBytes, long UsedBytes,
    int MaximumPayloadBytes, string ProcessingHolder, string ProducerHolder, bool RequiresReview, bool CleanupEligible,
    IReadOnlyList<ProviderPayloadDescriptor> Payloads);
/// <summary>Checkpoint write disposition and retained execution snapshot when available.</summary>
/// <param name="Disposition">Classification of this bounded operation.</param>
/// <param name="Execution">Retained provider snapshot returned by the write.</param>
public sealed record ProviderWriteResult(ProviderWriteDisposition Disposition, ProviderExecutionSnapshot? Execution = null);

/// <summary>Must positively verify durable final artifacts and their approved recovery disposition.
/// Outbox publication alone is insufficient. A missing verifier must retain checkpoint content.</summary>
public interface IProviderCheckpointCleanupVerifier
{
    /// <summary>Positively verifies the terminal outcome and final artifact evidence before checkpoint payload cleanup.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="outcomeBody">Retained terminal envelope whose binding is verified before use.</param>
    /// <param name="payloads">Digest/length descriptors for retained private checkpoint payloads.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding true only when the required positive terminal artifact proof succeeds.</returns>
    Task<bool> VerifyAsync(JobKey job, string outcomeBody, IReadOnlyList<ProviderPayloadDescriptor> payloads,
        CancellationToken cancellationToken);
}

/// <summary>Internal provider checkpoints. Public artifact roles and terminal job/outbox authority remain separate.</summary>
public interface IProviderExecutionStore
{
    /// <summary>Creates or validates an immutable provider binding and bounded storage reservation under the live job lease.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="binding">Immutable provider, resource, model and API identity.</param>
    /// <param name="limits">Retained maximum submission attempts, status calls and read failures.</param>
    /// <param name="reservationBytes">Checkpoint capacity reserved before execution, in bytes.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    Task<ProviderWriteResult> BeginAsync(ExecutionLease lease, ProviderExecutionBinding binding,
        ProviderExecutionLimits limits, long reservationBytes, CancellationToken cancellationToken = default);
    /// <summary>Reads the durable provider checkpoint for the exact request generation.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the durable provider checkpoint, or null before initialization.</returns>
    Task<ProviderExecutionSnapshot?> ReadAsync(JobKey job, CancellationToken cancellationToken = default);
    /// <summary>Fences a phase/counter update and immutable payload writes by lease and expected revision, optionally releasing execution ownership.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="expectedRevision">Checkpoint revision required for a fenced write.</param>
    /// <param name="progress">New durable provider phase, counters and due time.</param>
    /// <param name="payloads">Immutable private checkpoint payloads to persist with the state transition.</param>
    /// <param name="releaseLease">Whether a successful checkpoint update relinquishes execution ownership.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    Task<ProviderWriteResult> SaveAsync(ExecutionLease lease, long expectedRevision, ProviderProgress progress,
        IReadOnlyList<ProviderPayloadWrite> payloads, bool releaseLease = false, CancellationToken cancellationToken = default);
    /// <summary>Returns private checkpoint bytes after verifying their descriptor.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="kind">Private checkpoint payload role to read or encode.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    Task<byte[]> ReadPayloadAsync(JobKey job, ProviderPayloadKind kind, CancellationToken cancellationToken = default);
    /// <summary>Lists bounded recoverable provider jobs whose persisted next-due time has arrived.</summary>
    /// <param name="maximum">Maximum number of eligible request-generation identities returned in this batch.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a bounded set of exact request/generation identities eligible for this scheduling or cleanup query.</returns>
    Task<IReadOnlyList<JobKey>> ListDueAsync(int maximum, CancellationToken cancellationToken = default);
    /// <summary>Lists terminal provider jobs eligible for cleanup evaluation.</summary>
    /// <param name="maximum">Maximum number of eligible request-generation identities returned in this batch.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding a bounded set of exact request/generation identities eligible for this scheduling or cleanup query.</returns>
    Task<IReadOnlyList<JobKey>> ListCleanupCandidatesAsync(int maximum, CancellationToken cancellationToken = default);
    /// <summary>Requires retained terminal disposition, retention and positive artifact proof before marking checkpoint cleanup eligible.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="expectedRevision">Checkpoint revision required for a fenced write.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    Task<ProviderWriteResult> MarkCleanupEligibleAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default);
    /// <summary>Removes eligible checkpoint payloads under revision fencing while retaining the execution identity.</summary>
    /// <param name="job">Exact durable request identifier and attempt generation.</param>
    /// <param name="expectedRevision">Checkpoint revision required for a fenced write.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced write disposition and retained execution snapshot when available.</returns>
    Task<ProviderWriteResult> CleanupAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default);
}
