namespace OcrService.Application.Engines;

// In-process boundary for OCR behavior; this is not an event or transport schema.
public interface IOcrProcessor
{
    Task<OcrResult> ProcessAsync(byte[] input, string mimeType, OcrOptions? options = null,
        CancellationToken cancellationToken = default);
}

// Archive is null when no archive is produced: it was not requested, or the
// document must not be modified (digitally signed or encrypted PDFs).
public sealed record OcrResult(string Text, byte[]? Archive, PaperlessAcl.Contracts.DocumentExtraction? Extraction = null);

// Provisional application-level classification; it is not a transport contract.
public sealed class OcrInvalidInputException(string message, Exception? innerException = null)
    : Exception(message, innerException);

// The media type is not one of the supported document types.
public sealed class OcrUnsupportedMediaTypeException(string message) : Exception(message);

public sealed class OcrProcessingException(string category, string safeCode, bool retryable,
    Exception? innerException = null) : Exception(safeCode, innerException)
{
    public string Category { get; } = category;
    public string SafeCode { get; } = safeCode;
    public bool Retryable { get; } = retryable;
}
