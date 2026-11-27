using System.Text.Json;

namespace OcrService.Application.Artifacts;

/// <summary>Service-owned reasons for retaining an artifact namespace.</summary>
public enum ArtifactHoldRole
{
    /// <summary>Keeps staged input available while the service reads or resumes processing.</summary>
    ServiceProcessing,
    /// <summary>Keeps generated output available until durable terminal processing is known.</summary>
    ServiceProducer,
}

/// <summary>Service view of the I4 artifact volume (D07). The service reads ACL-staged input under
/// a processing hold and writes immutable outputs under a producer hold. It never creates request
/// namespaces, records dispositions, touches ACL holds or deletes bytes.</summary>
public interface IArtifactStore
{
    /// <summary>Idempotent for the same holder and role; fails with NAMESPACE_CLOSED once cleanup started.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    Task AcquireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken);

    /// <summary>Idempotent. Call only after the terminal outcome is committed and all IO finished.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    Task ReleaseHoldAsync(Guid requestId, string holderId, CancellationToken cancellationToken);

    /// <summary>Returns the bytes only after the G5 input descriptor and the stored bytes agree.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="inputArtifact">Validated staged-input descriptor from the request.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, CancellationToken cancellationToken);

    /// <summary>Reads staged input under the caller's live processing hold and validates its schema-specific descriptor.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="inputArtifact">Validated staged-input descriptor from the request.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="schemaId">Accepted event schema selecting the descriptor rules.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the exact bounded artifact, rendition or checkpoint bytes produced or verified by this boundary.</returns>
    Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, string schemaId, CancellationToken cancellationToken) =>
        ReadInputAsync(requestId, inputArtifact, holderId, cancellationToken);

    /// <summary>Stores an immutable <c>working_archive</c> or <c>text</c> output and returns its G5 descriptor.</summary>
    /// <param name="requestId">Stable request identifier retained across delivery and recovery.</param>
    /// <param name="role">Artifact role allowed by this boundary.</param>
    /// <param name="content">Exact content bytes consumed by this operation.</param>
    /// <param name="holderId">Caller-owned live artifact hold identifier.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the immutable shared-volume output descriptor bound to the stored bytes.</returns>
    Task<JsonElement> WriteOutputAsync(Guid requestId, string role, ReadOnlyMemory<byte> content, string holderId,
        CancellationToken cancellationToken);
}

/// <summary>Safe, stable failure code. Retryable only for storage unavailability, never for integrity.</summary>
/// <param name="code">Stable non-sensitive artifact failure code.</param>
/// <param name="retryable">Whether the classified failure permits retry under the caller's policy.</param>
/// <param name="innerException">Underlying local exception retained as diagnostic context.</param>
public sealed class ArtifactException(string code, bool retryable = false, Exception? innerException = null)
    : Exception(code, innerException)
{
    /// <summary>Stable artifact failure code suitable for crossing the processing boundary.</summary>
    public string Code { get; } = code;
    /// <summary>Whether storage unavailability permits a later attempt; integrity failures remain terminal.</summary>
    public bool Retryable { get; } = retryable;
}
