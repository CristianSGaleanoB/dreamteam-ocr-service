namespace OcrService.Application.Engines;

/// <summary>Prepares an engine-local rendition inside the caller-owned private workspace and deadline.
/// Implementations never replace the request input, publish artifacts or acquire document authority.</summary>
public interface IOcrInputPreparation
{
    IReadOnlyCollection<string> MediaTypes { get; }
    Task<PreparedOcrInput> PrepareAsync(OcrInput input, OcrOptions options, string scratch, CancellationToken cancellationToken);
}
