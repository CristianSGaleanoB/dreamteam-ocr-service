namespace OcrService.Application.Jobs;

public readonly record struct JobKey(Guid RequestId, long Generation);
public enum JobState { Pending, Leased, Completed }
public enum AdmissionDisposition { Admitted, Duplicate, Conflict }
public enum CompletionDisposition { Completed, Duplicate, Conflict, LeaseLost, Deferred }
public sealed record ExecutionLease(JobKey Job, Guid Token, string Owner, DateTimeOffset ExpiresAt, long Revision);
public sealed record JobSnapshot(JobKey Key, string RequestBody, JobState State, long Revision,
    ExecutionLease? Lease, string? OutcomeBody, DateTimeOffset? AdmittedAt = null);
public sealed record AdmissionResult(AdmissionDisposition Disposition, JobSnapshot? Job);

/// <summary>Processing records only. A completed job is never canonical document application.</summary>
public interface IJobStore
{
    Task<AdmissionResult> AdmitAsync(string requestBody, CancellationToken cancellationToken = default);
    Task<JobSnapshot?> ReadAsync(JobKey key, CancellationToken cancellationToken = default);
    Task<ExecutionLease?> TryAcquireAsync(JobKey key, string owner, CancellationToken cancellationToken = default);
    Task<ExecutionLease?> RenewAsync(ExecutionLease lease, CancellationToken cancellationToken = default);
    Task<CompletionDisposition> CompleteAsync(ExecutionLease lease, string outcomeBody,
        CancellationToken cancellationToken = default);
}

public enum StorageFailureKind { Unavailable, RetryableTransaction, Rejected, OutcomeUnknown }

/// <summary>Contains no provider exception, connection string, event body or secret.
/// OutcomeUnknown requires a durable read using the original identity, never blind replay.</summary>
public sealed class OcrStorageException(StorageFailureKind kind) : Exception($"OCR_STORAGE_{kind.ToString().ToUpperInvariant()}")
{
    public StorageFailureKind Kind { get; } = kind;
}
