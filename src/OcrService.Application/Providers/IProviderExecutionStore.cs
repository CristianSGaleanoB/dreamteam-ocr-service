using OcrService.Application.Jobs;

namespace OcrService.Application.Providers;

public enum ProviderExecutionPhase { Preparing, Prepared, SubmissionReserved, Rejected, Submitted, Retrieving, ResultReady, SubmissionUnknown, Failed, Terminal }
public enum ProviderPayloadKind { PreparedInput, PreparedEvidence, ResultText, ResultEvidence, ResultPdf }
public enum ProviderWriteDisposition { Applied, Duplicate, LeaseLost, Conflict, CapacityUnavailable }
public enum ProviderExecutionFailure { DeadlineExceeded, RetryExhausted, Authentication, Authorization, InvalidRequest, UnsupportedContent,
    ContentTooLarge, InvalidResponse, CapacityUnavailable, ProviderFailed, Network, Throttled, Timeout, ProviderUnavailable, OperationMissing, SubmissionUnknown }

public sealed record ProviderExecutionBinding(OcrProviderPolicy Policy, string ResourceAlias, string ModelId, string ApiVersion);
public sealed record ProviderExecutionLimits(int MaximumSubmissionAttempts, int MaximumStatusCalls, int MaximumReadFailures);
public sealed record ProviderProgress(ProviderExecutionPhase Phase, DateTimeOffset NextDueAt,
    Guid? SubmissionId = null, Guid? OperationId = null, int SubmissionAttempts = 0, int StatusCalls = 0,
    int ReadFailures = 0, int? RejectionStatus = null, ProviderExecutionFailure? LastFailure = null);
public sealed record ProviderPayloadWrite(ProviderPayloadKind Kind, ReadOnlyMemory<byte> Content);
public sealed record ProviderPayloadDescriptor(ProviderPayloadKind Kind, string Sha256, int ByteLength);
public sealed record ProviderExecutionSnapshot(JobKey Job, ProviderExecutionBinding Binding, ProviderExecutionLimits Limits,
    DateTimeOffset Deadline, ProviderProgress Progress, long Revision, long ReservedBytes, long UsedBytes,
    int MaximumPayloadBytes, string ProcessingHolder, string ProducerHolder, bool RequiresReview, bool CleanupEligible,
    IReadOnlyList<ProviderPayloadDescriptor> Payloads);
public sealed record ProviderWriteResult(ProviderWriteDisposition Disposition, ProviderExecutionSnapshot? Execution = null);

/// <summary>Must positively verify durable final artifacts and their approved recovery disposition.
/// Outbox publication alone is insufficient. A missing verifier must retain checkpoint content.</summary>
public interface IProviderCheckpointCleanupVerifier
{
    Task<bool> VerifyAsync(JobKey job, string outcomeBody, IReadOnlyList<ProviderPayloadDescriptor> payloads,
        CancellationToken cancellationToken);
}

/// <summary>Internal provider checkpoints. Public artifact roles and terminal job/outbox authority remain separate.</summary>
public interface IProviderExecutionStore
{
    Task<ProviderWriteResult> BeginAsync(ExecutionLease lease, ProviderExecutionBinding binding,
        ProviderExecutionLimits limits, long reservationBytes, CancellationToken cancellationToken = default);
    Task<ProviderExecutionSnapshot?> ReadAsync(JobKey job, CancellationToken cancellationToken = default);
    Task<ProviderWriteResult> SaveAsync(ExecutionLease lease, long expectedRevision, ProviderProgress progress,
        IReadOnlyList<ProviderPayloadWrite> payloads, bool releaseLease = false, CancellationToken cancellationToken = default);
    Task<byte[]> ReadPayloadAsync(JobKey job, ProviderPayloadKind kind, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<JobKey>> ListDueAsync(int maximum, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<JobKey>> ListCleanupCandidatesAsync(int maximum, CancellationToken cancellationToken = default);
    Task<ProviderWriteResult> MarkCleanupEligibleAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default);
    Task<ProviderWriteResult> CleanupAsync(JobKey job, long expectedRevision, CancellationToken cancellationToken = default);
}
