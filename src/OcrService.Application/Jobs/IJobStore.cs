namespace OcrService.Application.Jobs;

/// <summary>Durable job identity combining a request with its attempt generation.</summary>
/// <param name="RequestId">Stable integration request identifier.</param>
/// <param name="Generation">Positive attempt generation distinguishing reprocessing work.</param>
public readonly record struct JobKey(Guid RequestId, long Generation);
/// <summary>Service processing state, independent of canonical Django document application.</summary>
public enum JobState {
    /// <summary>Admitted work without a current execution lease.</summary>
    Pending,
    /// <summary>Work assigned to a fenced execution owner until lease expiry.</summary>
    Leased,
    /// <summary>A terminal success or failure outcome has been durably recorded.</summary>
    Completed }
/// <summary>Result of admitting a request against its durable identity.</summary>
public enum AdmissionDisposition {
    /// <summary>A new matching processing record was created.</summary>
    Admitted,
    /// <summary>The existing identity already contains the same request.</summary>
    Duplicate,
    /// <summary>The identity is bound to different request content.</summary>
    Conflict }
/// <summary>Result of attempting terminal processing under an execution lease.</summary>
public enum CompletionDisposition {
    /// <summary>The terminal outcome and outbox entry were committed.</summary>
    Completed,
    /// <summary>An identical terminal outcome was already retained.</summary>
    Duplicate,
    /// <summary>The terminal outcome conflicts with retained state.</summary>
    Conflict,
    /// <summary>The supplied execution lease no longer authorizes a write.</summary>
    LeaseLost,
    /// <summary>Provider progress is retained for a later execution step; the request remains pending.</summary>
    Deferred }
/// <summary>Fencing token, owner and revision for one bounded period of job execution.</summary>
/// <param name="Job">Request and generation owning this record.</param>
/// <param name="Token">Unpredictable execution fencing token.</param>
/// <param name="Owner">Execution owner identity.</param>
/// <param name="ExpiresAt">Absolute lease expiry.</param>
/// <param name="Revision">Durable state or evidence revision.</param>
public sealed record ExecutionLease(JobKey Job, Guid Token, string Owner, DateTimeOffset ExpiresAt, long Revision);
/// <summary>Durable request, lease and optional terminal outcome read from the service job store.</summary>
/// <param name="Key">Request and generation identifying the retained job.</param>
/// <param name="RequestBody">Canonical retained request envelope.</param>
/// <param name="State">Service processing state.</param>
/// <param name="Revision">Durable state or evidence revision.</param>
/// <param name="Lease">Current execution lease, when present.</param>
/// <param name="OutcomeBody">Immutable terminal event, when committed.</param>
/// <param name="AdmittedAt">Original durable admission time used to retain the deadline.</param>
public sealed record JobSnapshot(JobKey Key, string RequestBody, JobState State, long Revision,
    ExecutionLease? Lease, string? OutcomeBody, DateTimeOffset? AdmittedAt = null);
/// <summary>Admission classification together with the retained processing record when available.</summary>
/// <param name="Disposition">Classification of this bounded operation.</param>
/// <param name="Job">Request and generation owning this record.</param>
public sealed record AdmissionResult(AdmissionDisposition Disposition, JobSnapshot? Job);

/// <summary>Processing records only. A completed job is never canonical document application.</summary>
public interface IJobStore
{
    /// <summary>Atomically admits a validated request or reports the matching duplicate or identity conflict.</summary>
    /// <param name="requestBody">Retained canonical request envelope.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the admitted or matching retained job, or an explicit identity conflict.</returns>
    Task<AdmissionResult> AdmitAsync(string requestBody, CancellationToken cancellationToken = default);
    /// <summary>Reads the service processing record for the exact request and generation.</summary>
    /// <param name="key">Exact request and generation identity.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the retained exact-generation job, or null when absent.</returns>
    Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default);
    /// <summary>Attempts to acquire an execution lease for pending or expired work.</summary>
    /// <param name="key">Exact request and generation identity.</param>
    /// <param name="owner">Execution owner identity requesting the lease.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the live acquired/renewed lease, or null when this caller does not own execution.</returns>
    Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default);
    /// <summary>Extends a matching live execution lease, returning null when ownership is lost.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the live acquired/renewed lease, or null when this caller does not own execution.</returns>
    Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default);
    /// <summary>Fences terminal completion and records the outcome with its outbox entry in the store's transaction.</summary>
    /// <param name="lease">Live fenced execution ownership for the request generation.</param>
    /// <param name="outcomeBody">Retained terminal envelope whose binding is verified before use.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the fenced completion, duplicate/conflict, ownership-loss or deferral disposition.</returns>
    Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string outcomeBody,
        CancellationToken cancellationToken = default);
}

/// <summary>Safe storage failure classification used by recovery callers.</summary>
public enum StorageFailureKind {
    /// <summary>Storage could not be reached or used.</summary>
    Unavailable,
    /// <summary>A transaction failed in a way that permits a bounded retry.</summary>
    RetryableTransaction,
    /// <summary>Storage rejected the operation without an uncertain commit.</summary>
    Rejected,
    /// <summary>The caller cannot prove whether the write committed; reread the original identity.</summary>
    OutcomeUnknown }

/// <summary>Contains no provider exception, connection string, event body or secret.
/// OutcomeUnknown requires a durable read using the original identity, never blind replay.</summary>
/// <param name="kind">Safe PostgreSQL failure classification.</param>
public sealed class OcrStorageException(StorageFailureKind kind) : Exception($"OCR_STORAGE_{kind.ToString().ToUpperInvariant()}")
{
    /// <summary>Safe classification without database details or event payloads.</summary>
    public StorageFailureKind Kind { get; } = kind;
}
