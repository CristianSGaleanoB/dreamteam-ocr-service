using System.Text.Json;

namespace OcrService.Application.Artifacts;

public enum ArtifactHoldRole
{
    ServiceProcessing,
    ServiceProducer,
}

/// <summary>Service view of the I4 artifact volume (D07). The service reads ACL-staged input under
/// a processing hold and writes immutable outputs under a producer hold. It never creates request
/// namespaces, records dispositions, touches ACL holds or deletes bytes.</summary>
public interface IArtifactStore
{
    /// <summary>Idempotent for the same holder and role; fails with NAMESPACE_CLOSED once cleanup started.</summary>
    Task AcquireHoldAsync(Guid requestId, string holderId, ArtifactHoldRole role, CancellationToken cancellationToken);

    /// <summary>Idempotent. Call only after the terminal outcome is committed and all IO finished.</summary>
    Task ReleaseHoldAsync(Guid requestId, string holderId, CancellationToken cancellationToken);

    /// <summary>Returns the bytes only after the G5 input descriptor and the stored bytes agree.</summary>
    Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, CancellationToken cancellationToken);

    Task<byte[]> ReadInputAsync(Guid requestId, JsonElement inputArtifact, string holderId, string schemaId, CancellationToken cancellationToken) =>
        ReadInputAsync(requestId, inputArtifact, holderId, cancellationToken);

    /// <summary>Stores an immutable <c>working_archive</c> or <c>text</c> output and returns its G5 descriptor.</summary>
    Task<JsonElement> WriteOutputAsync(Guid requestId, string role, ReadOnlyMemory<byte> content, string holderId,
        CancellationToken cancellationToken);
}

/// <summary>Safe, stable failure code. Retryable only for storage unavailability, never for integrity.</summary>
public sealed class ArtifactException(string code, bool retryable = false, Exception? innerException = null)
    : Exception(code, innerException)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}
