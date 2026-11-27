namespace OcrService.Application.Engines;

/// <summary>Prepares an engine-local rendition inside the caller-owned private workspace and deadline.
/// Implementations never replace the request input, publish artifacts or acquire document authority.</summary>
public interface IOcrInputPreparation
{
    /// <summary>Declared media types that this preparation adapter can turn into an engine-local PDF.</summary>
    IReadOnlyCollection<string> MediaTypes { get; }
    /// <summary>Produces a private PDF rendition inside the supplied workspace and cancellation scope.</summary>
    /// <param name="input">Original document bytes and their declared media type.</param>
    /// <param name="options">Saved effective recognition, image-processing and document-output options.</param>
    /// <param name="scratch">Caller-owned private processing workspace.</param>
    /// <param name="cancellationToken">Cooperative cancellation for this operation and its delegated I/O.</param>
    /// <returns>A task yielding the private prepared PDF path; its workspace remains caller-owned.</returns>
    Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken cancellationToken);
}
